using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Data;
using GseTechPro.Devices;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>HD / VCI Onboard Test page: detected modules as buttons, each with the OEM tests packages describe for it.</summary>
public sealed class OemOnboardTestTests
{
    private static OemPackageSession Package() => new()
    {
        PackageId = "test.pkg",
        PackageName = "Test Package",
        Ecus = new[]
        {
            new OemEcu { Id = "abs_ecu", Name = "Anti-lock brake module", SourceAddress = 0x0B },
            new OemEcu { Id = "body_ctl", Name = "Body controller" },
            new OemEcu { Id = "door_l", Name = "Left door module" },
        },
        Actuators = new[]
        {
            new OemActuatorTest { Id = "abs_valve", EcuId = "abs_ecu", Name = "ABS modulator valve cycle", Preconditions = new[] { "Wheels chocked." } },
            new OemActuatorTest { Id = "door_lock", EcuId = "door_l", Name = "Door lock actuator", Method = "routine", RequiresSecurityAccess = true },
        },
        Resets = new[]
        {
            new OemResetService { Id = "body_reset", EcuId = "body_ctl", Name = "Body module reset", Method = "ecu_reset" },
            new OemResetService { Id = "no_ecu", Name = "Not tied to a module" },
        },
    };

    [Theory]
    [InlineData("ABS #1", "ABS / Brakes")]
    [InlineData("Body Controller", "Body")]
    [InlineData("Driver Door Module", "Door")]
    [InlineData("Engine #1 (SIMULATED)", "Engine")]
    [InlineData("Transmission #1 (SIMULATED)", "Transmission")]
    [InlineData("Absorber widget", "Module")]
    [InlineData(null, "Module")]
    public void Classify_NamesTheSystem(string? text, string expected) =>
        Assert.Equal(expected, OemOnboardTestCatalog.Classify(text).System);

    [Theory]
    [InlineData("SA 0x0B", (byte)0x0B)]
    [InlineData("SA 11", (byte)11)]
    [InlineData("MID 136", null)]
    [InlineData("ECM", null)]
    public void ParseSourceAddress(string id, byte? expected) =>
        Assert.Equal(expected, OemOnboardTestCatalog.ParseSourceAddress(id));

    [Fact]
    public void Build_OneButtonPerDetectedModule_WithItsTests()
    {
        var detected = new[]
        {
            new EcuInfo { Id = "SA 0x0B", Description = "Brakes - ABS" },
            new EcuInfo { Id = "body_ctl", Description = "Body" },
            new EcuInfo { Id = "SA 0x31", Description = "Cab Controller Door" },
            new EcuInfo { Id = "SA 0x0B", Description = "duplicate" },
            new EcuInfo { Id = "SA 0x17", Description = "Instrument Cluster" },
        };

        var modules = OemOnboardTestCatalog.Build(detected, new[] { Package() });

        Assert.Equal(4, modules.Count);

        var abs = modules[0];
        Assert.Equal("ABS / Brakes", abs.SystemName);
        var valve = Assert.Single(abs.Tests);
        Assert.Equal("ABS modulator valve cycle", valve.Name);
        Assert.Equal("", valve.MatchNote); // matched by J1939 address
        Assert.Contains("Wheels chocked.", valve.PreconditionsText);

        var body = modules[1];
        Assert.Equal("Body module reset", Assert.Single(body.Tests).Name);

        var door = modules[2];
        var lockTest = Assert.Single(door.Tests);
        Assert.Contains("Matched by system (Door)", lockTest.MatchNote);
        Assert.Contains("routine control $31", lockTest.KindText);
        Assert.Contains("security access", lockTest.KindText);

        Assert.Empty(modules[3].Tests); // nothing invented for a module the package does not describe
        Assert.Equal("No OEM tests", modules[3].TestCountText);
    }

    [Fact]
    public void Build_WithoutPackages_StillShowsDetectedModules()
    {
        var modules = OemOnboardTestCatalog.Build(
            new[] { new EcuInfo { Id = "SA 0x00", Description = "Engine #1" } },
            Array.Empty<OemPackageSession>());

        var engine = Assert.Single(modules);
        Assert.Equal("Engine", engine.SystemName);
        Assert.Empty(engine.Tests);
    }

    private static async Task<MainShellViewModel> CreateAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"gse-onboard-{Guid.NewGuid():N}.db");
        var data = new DataServices(new DatabaseOptions { DatabasePath = dbPath });
        await data.InitializeAsync();
        return new MainShellViewModel(data, new DiagnosticAdapterFactory());
    }

    [Theory]
    [InlineData("Heavy Duty")]
    [InlineData("OemDiagnostics")]
    public async Task OnboardTestPage_Opens_AndDetectsSimulatorModules(string tool)
    {
        await using var vm = await CreateAsync();
        vm.ActiveTool = tool;
        var adapter = new DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();
        typeof(MainShellViewModel)
            .GetField("_activeAdapter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(vm, adapter);
        vm.IsConnected = true;

        var item = vm.CurrentModuleNavItems.Single(i => i.Key == MainShellViewModel.OemOnboardTestSectionKey);
        await vm.SelectSidebarItemAsync(item);

        Assert.Equal(MainShellViewModel.OemOnboardTestSectionKey, vm.ActiveSectionKey);
        Assert.Equal(tool, vm.ActiveTool);
        Assert.True(vm.IsDiagnosticsViewVisible);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.OemOnboardTestSectionVisibility);
        Assert.Contains(vm.OnboardModules, m => m.SystemName == "Engine");
        Assert.Contains(vm.OnboardModules, m => m.SystemName == "Transmission");
        Assert.StartsWith("SIMULATED", vm.OemOnboardStatusText);
    }

    [Fact]
    public async Task DetectModules_Disconnected_SaysConnectFirst()
    {
        await using var vm = await CreateAsync();
        vm.ActiveTool = "Heavy Duty";

        await vm.DetectOnboardModulesAsync();

        Assert.Empty(vm.OnboardModules);
        Assert.Contains("Connect to the vehicle first", vm.OemOnboardStatusText);
    }

    [Fact]
    public async Task SelectingAModule_ListsItsTests()
    {
        await using var vm = await CreateAsync();
        var module = OemOnboardTestCatalog.Build(
            new[] { new EcuInfo { Id = "SA 0x0B", Description = "ABS" } }, new[] { Package() }).Single();
        vm.OnboardModules.Add(module);

        vm.SelectedOnboardModule = module;

        Assert.Equal("ABS modulator valve cycle", Assert.Single(vm.OnboardModuleTests).Name);
        Assert.Contains("1 test", vm.OemOnboardTestsHeader);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.OnboardNoTestsVisibility);
    }

    private static OnboardTestRow TestRow(string name, string kind = "Actuator test (I/O control $2F)", string description = "") =>
        new(name, name, kind, description, "", "Source: x", "Test Package", "");

    [Theory]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("VALVE", true)]
    [InlineData("modulator cycle", true)]
    [InlineData("valve reset", false)]
    [InlineData("$2F", true)]
    [InlineData("rear axle", true)]
    [InlineData("door", false)]
    public void Filter_EveryWordMustMatchNameTypeOrDescription(string filter, bool expected) =>
        Assert.Equal(expected, MainShellViewModel.OnboardTestMatches(
            TestRow("ABS modulator valve cycle", description: "Cycles the rear axle valve."), filter));

    [Fact]
    public async Task Filter_NarrowsTheList_KeepsAcrossModules_AndClears()
    {
        await using var vm = await CreateAsync();
        var abs = new OnboardModuleButton("SA 0x0B", "ABS", "ABS / Brakes", "", new[]
        {
            TestRow("Front valve cycle"), TestRow("Rear valve cycle"), TestRow("Pump motor run"),
        });
        var door = new OnboardModuleButton("SA 0x31", "Door", "Door", "", new[] { TestRow("Lock valve") });

        vm.SelectedOnboardModule = abs;
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.OnboardTestFilterVisibility);

        vm.OnboardTestFilterText = "valve";
        Assert.Equal(2, vm.OnboardModuleTests.Count);
        Assert.Contains("2 of 3 tests match \"valve\"", vm.OemOnboardTestsHeader);

        vm.SelectedOnboardModule = door;
        Assert.Equal("Lock valve", Assert.Single(vm.OnboardModuleTests).Name);

        vm.ClearOnboardTestFilterCommand.Execute(null);
        Assert.Equal("", vm.OnboardTestFilterText);
        Assert.Single(vm.OnboardModuleTests);
        Assert.Equal("Door — 1 test", vm.OemOnboardTestsHeader);
    }

    [Fact]
    public async Task Filter_HiddenForModuleWithoutTests()
    {
        await using var vm = await CreateAsync();
        vm.SelectedOnboardModule = new OnboardModuleButton("SA 0x17", "Cluster", "Instrument Cluster", "", Array.Empty<OnboardTestRow>());

        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, vm.OnboardTestFilterVisibility);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.OnboardNoTestsVisibility);
    }

    [Fact]
    public async Task LongList_ShowsTheFirst50_AndSaysHowManyMore()
    {
        await using var vm = await CreateAsync();
        var tests = Enumerable.Range(1, 120).Select(i => TestRow(i % 2 == 0 ? $"Valve {i}" : $"Lamp {i}")).ToArray();
        vm.SelectedOnboardModule = new OnboardModuleButton("SA 0x00", "Engine", "Engine", "", tests);

        Assert.Equal(MainShellViewModel.MaxShownOnboardTests, vm.OnboardModuleTests.Count);
        Assert.Contains("first 50 of 120", vm.OnboardTestsMoreText);
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, vm.OnboardTestsMoreVisibility);

        vm.OnboardTestFilterText = "valve";
        Assert.Equal(50, vm.OnboardModuleTests.Count);
        Assert.All(vm.OnboardModuleTests, t => Assert.StartsWith("Valve", t.Name));
        Assert.Contains("first 50 of 60", vm.OnboardTestsMoreText);
        vm.OnboardTestFilterText = "valve 12";
        Assert.Equal("", vm.OnboardTestsMoreText);
    }
}
