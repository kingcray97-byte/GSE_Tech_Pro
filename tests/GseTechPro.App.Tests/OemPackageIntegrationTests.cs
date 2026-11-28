using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GseTechPro.App.Services;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Data;
using GseTechPro.Devices;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// Wiring of the OEM data-package system (ADR-015) into the app: startup order and robustness, the active
/// package shown with the vehicle, DTC text lookup, and the Settings › OEM packages view-model logic.
/// All packages here are obviously fake test data.
/// </summary>
public sealed class OemPackageIntegrationTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "gse-app-oem-tests", Guid.NewGuid().ToString("N"));

    public OemPackageIntegrationTests() => Directory.CreateDirectory(_temp);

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

    // ---------- fixtures ----------

    private sealed class EmptyCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<VehicleYear> GetYears() => Array.Empty<VehicleYear>();
        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) => Array.Empty<VehicleMake>();
        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null) =>
            Array.Empty<VehicleModel>();
    }

    private string RootPath(string name = "oem") => Path.Combine(_temp, name);

    /// <summary>Builds a fake `.gseoem` for make "FakeMake" (tier 1). <paramref name="tamper"/> breaks a hash.</summary>
    private string BuildPackage(string version = "0.1.0", bool tamper = false, string id = "test.fake")
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["ecus.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { new OemEcu { Id = "ecu-a", Name = "Fake ECU A" } })),
            ["dtcs.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemDtc { DisplayCode = "FAKE-0001", Description = "Fake hydraulic pressure low", System = "transmission" },
                new OemDtc { DisplayCode = "FAKE-0003", Description = "  " },
            })),
            ["pids.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemPid { Id = "fake_pid_1", Name = "Fake output speed", Unit = "rpm", Scale = 0.5, Offset = 0 },
            })),
            ["vehicles.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemVehicleEntry { Year = 2020, Make = "FakeMake", Model = "FakeModel", Region = VehicleRegion.HeavyDuty },
            })),
        };

        var manifest = new OemPackageManifest
        {
            FormatVersion = 1,
            Id = id,
            Name = "Fake Test Package",
            Version = SemanticVersion.Parse(version),
            EngineApiMin = SemanticVersion.Parse("1.0.0"),
            EngineApiMax = SemanticVersion.Parse("1.9.0"),
            Tier = 1,
            Match = new OemMatchRules { Makes = new[] { "FakeMake" } },
            Capabilities = new[] { "read_dtc" },
            Files = files.Select(f => new OemFileEntry
            {
                Path = f.Key,
                Sha256 = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(),
                SizeBytes = f.Value.Length,
            }).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
            Source = "Fake test data (not a real manual)",
            CoverageNote = "TODO: needs spec from manual",
        };

        var path = Path.Combine(_temp, $"{id}-{version}{(tamper ? "-bad" : "")}.gseoem");
        using (var stream = new FileStream(path, FileMode.Create))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(zip, "manifest.json", Encoding.UTF8.GetBytes(OemPackageJson.SerializeManifest(manifest)));
            foreach (var (name, data) in files)
                Write(zip, name, tamper && name == "dtcs.json" ? Encoding.UTF8.GetBytes("[]") : data);
        }

        return path;
    }

    private static void Write(ZipArchive zip, string name, byte[] data)
    {
        using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        s.Write(data, 0, data.Length);
    }

    private static VehicleProfile FakeMakeProfile() => new() { Make = "FakeMake", Year = 2020, Region = VehicleRegion.HeavyDuty };

    private static async Task<MainShellViewModel> CreateViewModelAsync(OemPackageServices? services)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"gse-oempkg-{Guid.NewGuid():N}.db");
        var data = new DataServices(new DatabaseOptions { DatabasePath = dbPath });
        await data.InitializeAsync();
        return new MainShellViewModel(data, new DiagnosticAdapterFactory(), oemPackages: services);
    }

    private static void SetActiveAdapter(MainShellViewModel vm, IDiagnosticAdapter? adapter) =>
        typeof(MainShellViewModel)
            .GetField("_activeAdapter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(vm, adapter);

    // ---------- bootstrap ----------

    [Fact]
    public async Task Bootstrap_PackageSetResolvesBeforeGeneric_GenericStaysLastFallback()
    {
        var registry = new OemModuleRegistry();
        using var services = OemPackageServices.Bootstrap(registry, new EmptyCatalog(), RootPath());
        await services.Store!.InstallAsync(BuildPackage());

        Assert.Null(services.StartupError);
        Assert.Equal(new[] { PackageOemModuleSet.ModuleId, GenericOemModule.ModuleId }, registry.Modules.Select(m => m.Id));
        Assert.IsType<PackageOemModuleSet>(registry.Resolve(FakeMakeProfile()));
        Assert.IsType<GenericOemModule>(registry.Resolve(new VehicleProfile { Make = "Toyota" }));
    }

    [Fact]
    public void Bootstrap_NoPackagesInstalled_PackageSetDoesNotShadowGeneric()
    {
        var registry = new OemModuleRegistry();
        using var services = OemPackageServices.Bootstrap(registry, new EmptyCatalog(), RootPath());

        Assert.IsType<GenericOemModule>(registry.Resolve(FakeMakeProfile()));
        Assert.Equal(GenericOemModule.ModuleId, registry.Modules[^1].Id);
    }

    [Fact]
    public void Bootstrap_MissingRoot_IsCreatedAndStartsClean()
    {
        var root = RootPath(Path.Combine("does", "not", "exist", "yet"));

        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), root);

        Assert.Null(services.StartupError);
        Assert.NotNull(services.Store);
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void Bootstrap_RootIsAFile_DoesNotThrow_AndFallsBackToGeneric()
    {
        var file = Path.Combine(_temp, "not-a-folder");
        File.WriteAllText(file, "x");
        var registry = new OemModuleRegistry();
        var inner = new EmptyCatalog();
        var logged = new List<string>();

        var services = OemPackageServices.Bootstrap(registry, inner, file, logged.Add);

        Assert.NotNull(services.StartupError);
        Assert.Null(services.Store);
        Assert.Null(services.Modules);
        Assert.Same(inner, services.VehicleCatalog);
        Assert.Single(logged);
        Assert.Equal(new[] { GenericOemModule.ModuleId }, registry.Modules.Select(m => m.Id));
        Assert.IsType<GenericOemModule>(registry.Resolve(FakeMakeProfile()));
    }

    [Fact]
    public void Bootstrap_InvalidPathCharacters_DoesNotThrow()
    {
        var registry = new OemModuleRegistry();

        var services = OemPackageServices.Bootstrap(registry, new EmptyCatalog(), Path.Combine(_temp, "bad\0name"));

        Assert.NotNull(services.StartupError);
        Assert.Contains(registry.Modules, m => m.Id == GenericOemModule.ModuleId);
    }

    [Fact]
    public void Bootstrap_CorruptPackageFolders_AreIgnored()
    {
        var root = RootPath();
        Directory.CreateDirectory(Path.Combine(root, "test.broken"));
        File.WriteAllText(Path.Combine(root, "test.broken", "state.json"), "{ not json");
        Directory.CreateDirectory(Path.Combine(root, "test.nostate", "9.9.9"));

        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), root);

        Assert.Null(services.StartupError);
        Assert.Empty(services.Store!.List());
    }

    [Fact]
    public void Bootstrap_RootFromEnvironmentVariable_IsUsedWhenNoOverride()
    {
        var root = RootPath("from-env");
        var previous = Environment.GetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable, root);
            using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog());

            Assert.Equal(Path.GetFullPath(root), services.RootPath);
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            Environment.SetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable, previous);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ReadRootOverrideFromEnvironment_Blank_MeansNone(string? value)
    {
        var previous = Environment.GetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable, value);
            Assert.Null(OemPackageServices.ReadRootOverrideFromEnvironment());
        }
        finally
        {
            Environment.SetEnvironmentVariable(OemPackageServices.RootEnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task Bootstrap_PackageVehiclesAreMergedIntoTheCatalog()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await services.Store!.InstallAsync(BuildPackage());

        await services.VehicleCatalog.LoadAsync();

        Assert.Contains(services.VehicleCatalog.GetMakes(VehicleRegion.HeavyDuty), m => m.Name == "FakeMake");
    }

    // ---------- DTC text ----------

    private static OemPackageSession Session() => new()
    {
        PackageId = "test.fake",
        PackageName = "Fake Test Package",
        Version = SemanticVersion.Parse("0.1.0"),
        Tier = 1,
        Dtcs = new Dictionary<string, OemDtc>(StringComparer.OrdinalIgnoreCase)
        {
            ["FAKE-0001"] = new() { DisplayCode = "FAKE-0001", Description = "Fake hydraulic pressure low", System = "transmission", Source = "Fake manual p.1" },
            ["FAKE-0003"] = new() { DisplayCode = "FAKE-0003", Description = "  " },
        },
    };

    [Fact]
    public void DtcText_NoSession_ReturnsNull_SoLibraryTextIsUsed()
    {
        Assert.Null(OemDtcText.Resolve(null, "FAKE-0001"));
    }

    [Fact]
    public void DtcText_PackageHasDescription_UsesIt_WithCitation()
    {
        var result = OemDtcText.Resolve(Session(), "fake-0001")!;

        Assert.True(result.HasPackageText);
        Assert.Equal("Fake hydraulic pressure low", result.Description);
        Assert.Equal("transmission", result.System);
        Assert.Equal("Fake Test Package v0.1.0 (PIDs) — Fake manual p.1", result.Citation);
        Assert.Null(result.Note);
    }

    [Theory]
    [InlineData("FAKE-9999")]
    [InlineData("FAKE-0003")]
    [InlineData("")]
    [InlineData(null)]
    public void DtcText_PackageHasNoDescription_FallsBackQuietly_NothingInvented(string? code)
    {
        var result = OemDtcText.Resolve(Session(), code)!;

        Assert.False(result.HasPackageText);
        Assert.Null(result.Description);
        Assert.Equal("no description in package Fake Test Package", result.Note);
    }

    // ---------- active package with the vehicle ----------

    [Fact]
    public async Task VehicleSelected_PackageMatches_ShowsNameVersionTier_AndDescribesDtcs()
    {
        var root = RootPath();
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), root);
        await services.Store!.InstallAsync(BuildPackage());
        await using var vm = await CreateViewModelAsync(services);
        var adapter = new DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();
        SetActiveAdapter(vm, adapter);
        var profile = FakeMakeProfile();
        vm.VehicleSelectorPresenter = (_, _, _, _) => Task.FromResult<VehicleProfile?>(profile);

        await vm.OpenVehicleSelectorAsync(VehicleRegion.HeavyDuty, null);

        Assert.Equal("OEM package: Fake Test Package v0.1.0 (PIDs)", vm.ActiveOemPackageLabel);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.ActiveOemPackageVisibility);
        Assert.NotNull(vm.ActiveOemPackageSession);
        Assert.Equal("Fake hydraulic pressure low", vm.ActiveOemPackageSession!.LookupDtc("FAKE-0001")!.Description);
        Assert.Contains("OEM package: Fake Test Package", vm.StatusBannerMessage);
        Assert.DoesNotContain("No OEM module installed", vm.StatusBannerMessage);

        // Another vehicle, or a disconnect, never inherits the package.
        vm.SetActiveVehicle(null);
        Assert.Equal("", vm.ActiveOemPackageLabel);
        Assert.Null(vm.ActiveOemPackageSession);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.ActiveOemPackageVisibility);
    }

    [Fact]
    public async Task VehicleSelected_WithoutAdapter_ShowsPackageAsNotLoaded_NoSession()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await services.Store!.InstallAsync(BuildPackage());
        await using var vm = await CreateViewModelAsync(services);
        vm.VehicleSelectorPresenter = (_, _, _, _) => Task.FromResult<VehicleProfile?>(FakeMakeProfile());

        await vm.OpenVehicleSelectorAsync(VehicleRegion.HeavyDuty, null);

        Assert.Contains("Fake Test Package v0.1.0 (PIDs)", vm.ActiveOemPackageLabel);
        Assert.Contains("not loaded yet", vm.ActiveOemPackageLabel);
        Assert.Null(vm.ActiveOemPackageSession);
    }

    [Fact]
    public async Task VehicleSelected_NoPackageMatches_KeepsGenericMessage_AndNoPackageLabel()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await services.Store!.InstallAsync(BuildPackage());
        await using var vm = await CreateViewModelAsync(services);
        vm.VehicleSelectorPresenter = (_, _, _, _) => Task.FromResult<VehicleProfile?>(new VehicleProfile { Make = "Toyota" });

        await vm.OpenVehicleSelectorAsync(VehicleRegion.Asian, null);

        Assert.Equal("", vm.ActiveOemPackageLabel);
        Assert.Contains("No OEM module installed for Toyota", vm.StatusBannerMessage);
    }

    [Fact]
    public async Task PackageRemoved_WhileActive_ClearsThePackageFromTheVehicle()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await services.Store!.InstallAsync(BuildPackage());
        await using var vm = await CreateViewModelAsync(services);
        var adapter = new DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();
        SetActiveAdapter(vm, adapter);
        vm.VehicleSelectorPresenter = (_, _, _, _) => Task.FromResult<VehicleProfile?>(FakeMakeProfile());
        await vm.OpenVehicleSelectorAsync(VehicleRegion.HeavyDuty, null);
        Assert.NotNull(vm.ActiveOemPackageSession);

        await services.Store.RemoveAsync("test.fake");

        Assert.Null(vm.ActiveOemPackageSession);
        Assert.Equal("", vm.ActiveOemPackageLabel);
    }

    // ---------- Settings › OEM packages ----------

    [Fact]
    public void Rows_ActiveWithPrevious_ShowOneRow_RemovedShowsRestore()
    {
        var infos = new[]
        {
            new OemPackageInfo { Id = "a", Name = "Alpha", Version = SemanticVersion.Parse("2.0.0"), Tier = 1, IsActive = true, PreviousVersion = "1.0.0" },
            new OemPackageInfo { Id = "a", Name = "Alpha", Version = SemanticVersion.Parse("1.0.0"), Tier = 1, IsActive = false },
            new OemPackageInfo { Id = "b", Name = "Beta", Version = SemanticVersion.Parse("3.1.0"), Tier = 0, IsActive = false },
        };

        var rows = OemPackageRowViewModel.Build(infos);

        Assert.Equal(2, rows.Count);
        var alpha = rows[0];
        Assert.Equal("Alpha", alpha.Name);
        Assert.Equal("v2.0.0", alpha.VersionText);
        Assert.Equal("PIDs", alpha.TierBadge);
        Assert.Equal("Previous version kept: v1.0.0", alpha.PreviousText);
        Assert.True(alpha.CanRollback);
        Assert.True(alpha.CanRemove);

        var beta = rows[1];
        Assert.Equal("DTC only", beta.TierBadge);
        Assert.Equal("Removed", beta.StatusText);
        Assert.False(beta.CanRemove);
        Assert.True(beta.CanRollback);
    }

    [Fact]
    public void Rows_FirstInstall_HasNoPreviousAndCannotRollBack()
    {
        var row = new OemPackageRowViewModel(
            new OemPackageInfo { Id = "a", Name = "Alpha", Version = SemanticVersion.Parse("1.0.0"), Tier = 2, IsActive = true });

        Assert.Equal("", row.PreviousText);
        Assert.False(row.HasPreviousText);
        Assert.False(row.CanRollback);
        Assert.Equal("Addressing", row.TierBadge);
    }

    [Fact]
    public async Task Install_Valid_ListsPackage_ThenUpgradeKeepsPrevious_RollbackAndRemoveRestore()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await using var vm = await CreateViewModelAsync(services);

        await vm.InstallOemPackageFromPathAsync(BuildPackage("0.1.0"));
        Assert.Equal("Installed Fake Test Package v0.1.0 (PIDs).", vm.OemPackagesStatusMessage);
        Assert.Empty(vm.OemPackageErrors);
        var row = Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("v0.1.0", row.VersionText);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.NoOemPackagesVisibility);

        await vm.InstallOemPackageFromPathAsync(BuildPackage("0.2.0"));
        row = Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("v0.2.0", row.VersionText);
        Assert.Equal("Previous version kept: v0.1.0", row.PreviousText);

        await vm.RollbackOemPackageAsync(row);
        row = Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("v0.1.0", row.VersionText);

        await vm.RemoveOemPackageAsync(row);
        row = Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("Removed", row.StatusText);
        Assert.Contains("Roll back restores it", vm.OemPackagesStatusMessage);

        await vm.RollbackOemPackageAsync(row);
        row = Assert.Single(vm.InstalledOemPackages);
        Assert.True(row.IsActive);
    }

    [Fact]
    public async Task Install_RejectedPackage_ShowsValidationErrors_AndKeepsPackageInUse()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await using var vm = await CreateViewModelAsync(services);
        await vm.InstallOemPackageFromPathAsync(BuildPackage("0.1.0"));

        await vm.InstallOemPackageFromPathAsync(BuildPackage("0.2.0", tamper: true));

        Assert.Equal("Package not installed. The package in use was not changed.", vm.OemPackagesStatusMessage);
        Assert.NotEmpty(vm.OemPackageErrors);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.OemPackageErrorsVisibility);
        var row = Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("v0.1.0", row.VersionText);

        // A later good install clears the old errors.
        await vm.InstallOemPackageFromPathAsync(BuildPackage("0.3.0"));
        Assert.Empty(vm.OemPackageErrors);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.OemPackageErrorsVisibility);
    }

    [Fact]
    public async Task Install_MissingFile_ShowsMessage_DoesNotThrow()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await using var vm = await CreateViewModelAsync(services);

        await vm.InstallOemPackageFromPathAsync(Path.Combine(_temp, "nope.gseoem"));

        Assert.StartsWith("Package not installed", vm.OemPackagesStatusMessage);
        Assert.Empty(vm.InstalledOemPackages);
    }

    [Fact]
    public async Task Install_StoreUnavailable_SaysSo_DoesNotThrow()
    {
        var file = Path.Combine(_temp, "not-a-folder");
        File.WriteAllText(file, "x");
        var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), file);
        await using var vm = await CreateViewModelAsync(services);
        Assert.StartsWith("OEM packages are unavailable", vm.OemPackagesStatusMessage);

        await vm.InstallOemPackageFromPathAsync(BuildPackage());
        await vm.ReloadOemPackagesAsync();

        Assert.StartsWith("OEM packages are unavailable", vm.OemPackagesStatusMessage);
        Assert.Empty(vm.InstalledOemPackages);
        Assert.Equal("OEM packages are not available on this tablet.", vm.OemPackagesRootText);
    }

    [Fact]
    public async Task InstallCommand_PickerCancelled_DoesNothing()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await using var vm = await CreateViewModelAsync(services);
        vm.PickOemPackageFileAsync = () => Task.FromResult<string?>(null);

        await vm.InstallOemPackageAsync();

        Assert.Equal("", vm.OemPackagesStatusMessage);
        Assert.Empty(vm.InstalledOemPackages);
    }

    [Fact]
    public async Task InstallCommand_PicksFile_Installs()
    {
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), RootPath());
        await using var vm = await CreateViewModelAsync(services);
        var package = BuildPackage();
        vm.PickOemPackageFileAsync = () => Task.FromResult<string?>(package);

        await vm.InstallOemPackageAsync();

        Assert.Single(vm.InstalledOemPackages);
    }

    [Fact]
    public async Task Reload_PicksUpPackageCopiedIntoTheFolder()
    {
        var root = RootPath();
        using var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), root);
        await using var vm = await CreateViewModelAsync(services);
        // A second store instance stands in for IT copying a package into the folder.
        var other = new OemPackageStore(root);
        await other.InstallAsync(BuildPackage());
        Assert.Empty(vm.InstalledOemPackages);

        await vm.ReloadOemPackagesAsync();

        Assert.Single(vm.InstalledOemPackages);
        Assert.Equal("Reloaded: 1 package(s) active.", vm.OemPackagesStatusMessage);
    }

    [Fact]
    public async Task ViewModel_WithoutOemPackages_StillHasGenericModule_AndEmptyPackageList()
    {
        await using var vm = await CreateViewModelAsync(null);

        Assert.Contains(vm.OemModules.Modules, m => m.Id == GenericOemModule.ModuleId);
        Assert.Empty(vm.InstalledOemPackages);
        Assert.Equal("", vm.ActiveOemPackageLabel);
    }
}
