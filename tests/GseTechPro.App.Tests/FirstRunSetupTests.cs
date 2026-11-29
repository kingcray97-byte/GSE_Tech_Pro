using GseTechPro.App.Services;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Units;
using GseTechPro.Data;
using GseTechPro.Devices;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// First start after setup: setup's first-run-config.json (silent install) and the --first-run-wizard dialog
/// (interactive install). All names here are obviously fake.
/// </summary>
public sealed class FirstRunSetupTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "gse-firstrun-tests", Guid.NewGuid().ToString("N"));

    public FirstRunSetupTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Exactly the shape setup writes (WriteFirstRunConfig: one line, no spaces).</summary>
    private string WriteConfig(
        string shop = "Fake Test Shop", string units = "metric", string techs = "[\"Tech One\",\"Tech Two\"]",
        string devices = "[\"rlink-x3\",\"picoscope\"]", string dataDir = "", bool allowCloud = false)
    {
        var path = Path.Combine(_temp, "first-run-config.json");
        File.WriteAllText(path,
            "{\"shop_name\":\"" + shop + "\",\"default_unit_system\":\"" + units + "\",\"data_dir\":\"" + dataDir.Replace("\\", "\\\\") +
            "\",\"technicians\":" + techs + ",\"devices\":" + devices + ",\"install_local_model\":true,\"allow_cloud_ai\":" +
            (allowCloud ? "true" : "false") + ",\"shop_server_url\":\"\",\"check_updates_on_startup\":true}");
        return path;
    }

    private async Task<(MainShellViewModel Vm, DataServices Data)> CreateAsync(string? configPath)
    {
        var data = new DataServices(new DatabaseOptions { DatabasePath = Path.Combine(_temp, $"db-{Guid.NewGuid():N}.db") });
        await data.InitializeAsync();
        var vm = new MainShellViewModel(data, new DiagnosticAdapterFactory())
        {
            FirstRunConfigPath = configPath ?? Path.Combine(_temp, "missing.json"),
        };
        return (vm, data);
    }

    private static async Task<List<string>> TechNames(DataServices data) =>
        (await data.Technicians.GetAllAsync()).Select(t => t.DisplayName).OrderBy(n => n).ToList();

    // ---------- reading setup's file ----------

    [Fact]
    public void Config_ReadsSetupsFormat()
    {
        var config = FirstRunConfig.TryLoad(WriteConfig(techs: "[\" Tech One \",\"\",\"tech one\",\"Tech Two\"]"), out var error);

        Assert.Null(error);
        Assert.NotNull(config);
        Assert.Equal("Fake Test Shop", config!.ShopName);
        Assert.Equal(UnitSystem.Metric, FirstRunConfig.ParseUnitSystem(config.DefaultUnitSystem));
        Assert.Equal(new[] { "Tech One", "Tech Two" }, config.Technicians); // trimmed, blank and duplicate dropped
        Assert.Equal(new[] { "rlink-x3", "picoscope" }, config.Devices);
        Assert.True(config.CheckUpdatesOnStartup);
        Assert.True(config.HasValues);
        Assert.Equal(64, config.ContentHash.Length);
    }

    [Fact]
    public void Config_MissingIsNotAnError_BrokenSaysWhy()
    {
        Assert.Null(FirstRunConfig.TryLoad(Path.Combine(_temp, "none.json"), out var missing));
        Assert.Null(missing);

        var broken = Path.Combine(_temp, "broken.json");
        File.WriteAllText(broken, "{ not json");
        Assert.Null(FirstRunConfig.TryLoad(broken, out var error));
        Assert.StartsWith("first-run-config.json could not be read", error);
    }

    [Fact]
    public void Config_InteractiveInstallBlanks_HaveNoValues()
    {
        var config = FirstRunConfig.TryLoad(WriteConfig(shop: "", units: "", techs: "[]", devices: "[]"), out _);

        Assert.False(config!.HasValues);
    }

    [Theory]
    [InlineData(new[] { "GseTechPro.App.exe", "--first-run-wizard" }, true)]
    [InlineData(new[] { "GseTechPro.App.exe", "--FIRST-RUN-WIZARD" }, true)]
    [InlineData(new[] { "GseTechPro.App.exe" }, false)]
    [InlineData(new[] { "GseTechPro.App.exe", "--first-run" }, false)]
    public void WizardSwitch_IsRecognised(string[] args, bool expected) =>
        Assert.Equal(expected, MainShellViewModel.WantsFirstRunWizard(args));

    // ---------- silent install: applied without asking ----------

    [Fact]
    public async Task SilentInstall_AppliesShopUnitsTechnicians_Once()
    {
        var (vm, data) = await CreateAsync(WriteConfig());

        var result = await vm.RunFirstRunAsync(wizardRequested: false);

        Assert.NotNull(result);
        var shop = Assert.Single(await data.Shops.GetAllAsync());
        Assert.Equal("Fake Test Shop", shop.Name);
        Assert.Equal(UnitSystem.Metric, shop.DefaultUnitSystem);
        Assert.Equal(new[] { "Tech One", "Tech Two" }, await TechNames(data));
        Assert.Equal(new[] { "rlink-x3", "picoscope" },
            await data.Settings.GetAsync<List<string>?>(FirstRunSetupService.StationDevicesKey, null));
        Assert.True(await data.Settings.GetAsync(FirstRunSetupService.CheckUpdatesKey, false));
        Assert.Equal("Fake Test Shop", vm.ShopNameText);
        Assert.Equal(UnitSystem.Metric, vm.CurrentUnitSystem);
        Assert.StartsWith("Shop setup applied:", vm.StatusBannerMessage);

        // Next start: already handled, nothing happens.
        Assert.Null(await vm.RunFirstRunAsync(wizardRequested: false));
        Assert.Equal(2, (await data.Technicians.GetAllAsync()).Count);
    }

    [Fact]
    public async Task ChangedConfig_IsAppliedAgain_AddsOnly_NeverRemoves()
    {
        var path = WriteConfig();
        var (vm, data) = await CreateAsync(path);
        await vm.RunFirstRunAsync(wizardRequested: false);

        WriteConfig(shop: "Fake Renamed Shop", techs: "[\"TECH ONE\",\"Tech Three\"]"); // IT pushed a new /CONFIG
        await vm.RunFirstRunAsync(wizardRequested: false);

        Assert.Equal("Fake Renamed Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
        Assert.Equal(new[] { "Tech One", "Tech Three", "Tech Two" }, await TechNames(data));
    }

    [Fact]
    public async Task InteractiveInstallBlanks_WithoutWizard_ChangeNothing()
    {
        var (vm, data) = await CreateAsync(WriteConfig(shop: "", units: "", techs: "[]", devices: "[]"));

        Assert.Null(await vm.RunFirstRunAsync(wizardRequested: false));

        Assert.Equal("Default Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
        Assert.Empty(await data.Technicians.GetAllAsync());
    }

    [Fact]
    public async Task NoConfigFile_NoWizard_DoesNothing()
    {
        var (vm, data) = await CreateAsync(null);

        Assert.Null(await vm.RunFirstRunAsync(wizardRequested: false));
        Assert.Equal("Default Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
    }

    [Fact]
    public async Task UnsupportedFields_AreReported_CloudStaysOff()
    {
        var (vm, data) = await CreateAsync(WriteConfig(dataDir: "D:\\GseData", allowCloud: true));

        var result = await vm.RunFirstRunAsync(wizardRequested: false);

        Assert.Equal(2, result!.Notes.Count);
        Assert.Contains("D:\\GseData", vm.StatusBannerMessage);
        Assert.Contains("stays off until an administrator", vm.StatusBannerMessage);
        Assert.False(await data.Settings.GetAsync(AiRoutingSettingsService.CloudAllowedKey, false));
    }

    // ---------- interactive install: the wizard ----------

    [Fact]
    public async Task Wizard_IsPrefilledFromSetup_AndSavesWhatTheTechnicianTyped()
    {
        var (vm, data) = await CreateAsync(WriteConfig());
        FirstRunWizardModel? shown = null;
        vm.ShowFirstRunWizardAsync = model =>
        {
            shown = model;
            model.ShopName = "Fake Edited Shop";
            model.IsMetric = false;
            model.TechniciansText = model.TechniciansText + "\nTech Four";
            return Task.FromResult(true);
        };

        await vm.RunFirstRunAsync(wizardRequested: true);

        Assert.NotNull(shown);
        Assert.Contains("rlink-x3, picoscope", shown!.DevicesText);
        var shop = Assert.Single(await data.Shops.GetAllAsync());
        Assert.Equal("Fake Edited Shop", shop.Name);
        Assert.Equal(UnitSystem.Imperial, shop.DefaultUnitSystem);
        Assert.Equal(new[] { "Tech Four", "Tech One", "Tech Two" }, await TechNames(data));

        // The config counts as handled: the next start does not re-apply setup's shop name over the edit.
        Assert.Null(await vm.RunFirstRunAsync(wizardRequested: false));
        Assert.Equal("Fake Edited Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
    }

    [Fact]
    public async Task Wizard_SkipStillAppliesSetupsValues()
    {
        var (vm, data) = await CreateAsync(WriteConfig());
        vm.ShowFirstRunWizardAsync = _ => Task.FromResult(false);

        await vm.RunFirstRunAsync(wizardRequested: true);

        Assert.Equal("Fake Test Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
    }

    [Fact]
    public async Task Wizard_FreshTablet_HidesTheSeedPlaceholder_SkipChangesNothing()
    {
        var (vm, data) = await CreateAsync(WriteConfig(shop: "", units: "", techs: "[]", devices: "[]"));
        FirstRunWizardModel? shown = null;
        vm.ShowFirstRunWizardAsync = model =>
        {
            shown = model;
            return Task.FromResult(false);
        };

        Assert.Null(await vm.RunFirstRunAsync(wizardRequested: true));

        Assert.Equal("", shown!.ShopName); // not "Default Shop"
        Assert.Contains("No devices were listed", shown.DevicesText);
        Assert.Equal("Default Shop", Assert.Single(await data.Shops.GetAllAsync()).Name);
    }

    [Fact]
    public async Task ShopSetup_RemovingANameInTheBox_DoesNotDeleteTheTechnician()
    {
        var (vm, data) = await CreateAsync(WriteConfig());
        await vm.RunFirstRunAsync(wizardRequested: false);
        vm.ShowFirstRunWizardAsync = model =>
        {
            model.TechniciansText = "Tech One";
            return Task.FromResult(true);
        };

        await vm.OpenShopSetupAsync();

        Assert.Equal(new[] { "Tech One", "Tech Two" }, await TechNames(data));
        Assert.Equal("Shop setup saved. Nothing changed.", vm.StatusBannerMessage);
    }
}
