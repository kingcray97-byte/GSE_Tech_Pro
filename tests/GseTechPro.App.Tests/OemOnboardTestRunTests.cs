using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Data;
using GseTechPro.Devices;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>Onboard Test Start / Stop: requests built from package data only, gated, simulator only.</summary>
public sealed class OemOnboardTestRunTests
{
    // Synthetic test data (not real module values): DID / routine ids exist only to exercise the request shapes.
    private static readonly OemPackageSession Pkg = new()
    {
        PackageId = "test.pkg",
        PackageName = "Test Package",
        Capabilities = new[] { "actuator_test", "reset_services" },
        Ecus = new[] { new OemEcu { Id = "abs_ecu", Name = "ABS module", RequestId = 0x7E0, ResponseId = 0x7E8 } },
    };

    private static OnboardTestRow Actuator(OemActuatorTest test, OemPackageSession? package = null) =>
        new OnboardTestRow(test.Id, test.Name, "", "", "", "", "Test Package", "") with
        {
            Actuator = test,
            Package = package ?? Pkg,
            PackageEcu = Pkg.Ecus[0],
            Preconditions = test.Preconditions,
            SafetyWarningRefs = test.SafetyWarningRefs,
        };

    private static OnboardTestRow Reset(OemResetService reset) =>
        new OnboardTestRow(reset.Id, reset.Name, "", "", "", "", "Test Package", "") with
        {
            Reset = reset,
            Package = Pkg,
            PackageEcu = Pkg.Ecus[0],
            Preconditions = reset.Preconditions,
            SafetyWarningRefs = reset.SafetyWarningRefs,
        };

    private static OemActuatorTest Valve(params string[] options) => new()
    {
        Id = "valve", EcuId = "abs_ecu", Name = "Valve cycle", Method = "io_control", Did = 0x1234,
        ControlOptions = options.Length == 0 ? new[] { "short_term_adjustment" } : options,
        Parameters = new[] { new OemServiceParameter { Name = "state", Type = "byte", Default = "1" } },
        Preconditions = new[] { "Wheels chocked." },
    };

    // ---- planner ----

    [Fact]
    public void Plan_IoControl_ShortTermAdjustment_WithStopReturningControl()
    {
        var plan = OemTestRequestPlanner.Plan(Actuator(Valve()));

        Assert.True(plan.CanStart);
        Assert.Equal(new byte[] { 0x2F, 0x12, 0x34, 0x03, 0x01 }, plan.Start);
        Assert.Equal(new byte[] { 0x2F, 0x12, 0x34, 0x00 }, plan.Stop);
    }

    [Fact]
    public void Plan_Routine_StartAndStop()
    {
        var plan = OemTestRequestPlanner.Plan(Actuator(new OemActuatorTest
        {
            Id = "r", EcuId = "abs_ecu", Name = "Bleed", Method = "routine", RoutineId = 0x0203, Session = 3,
        }));

        Assert.True(plan.CanStart);
        Assert.Equal(new byte[] { 0x31, 0x01, 0x02, 0x03 }, plan.Start);
        Assert.Equal(new byte[] { 0x31, 0x02, 0x02, 0x03 }, plan.Stop);
        Assert.Equal((byte)3, plan.Session);
    }

    [Fact]
    public void Plan_Resets()
    {
        Assert.Equal(new byte[] { 0x11, 0x01 },
            OemTestRequestPlanner.Plan(Reset(new OemResetService { Id = "a", Name = "a", Method = "ecu_reset", ResetType = 1 })).Start);
        Assert.Equal(new byte[] { 0x2E, 0x01, 0x48, 0x00, 0xFF },
            OemTestRequestPlanner.Plan(Reset(new OemResetService { Id = "b", Name = "b", Method = "did_write", Did = 0x0148, DataHex = "00 FF" })).Start);
        Assert.Null(OemTestRequestPlanner.Plan(Reset(new OemResetService { Id = "c", Name = "c", Method = "ecu_reset", ResetType = 1 })).Stop);
    }

    [Theory]
    [InlineData("nodid", "No DID recorded")]
    [InlineData("security", "security access")]
    [InlineData("noparam", "Needs a value for 'state'")]
    [InlineData("nooption", "No I/O control option")]
    public void Plan_MissingData_IsNotStartable_NothingGuessed(string kind, string expected)
    {
        var test = kind switch
        {
            "nodid" => Valve() with { Did = null },
            "security" => Valve() with { RequiresSecurityAccess = true },
            "noparam" => Valve() with { Parameters = new[] { new OemServiceParameter { Name = "state", Type = "byte" } } },
            _ => Valve() with { ControlOptions = Array.Empty<string>() },
        };

        var plan = OemTestRequestPlanner.Plan(Actuator(test));

        Assert.False(plan.CanStart);
        Assert.Contains(expected, plan.Reason);
        Assert.Empty(plan.Start);
    }

    [Fact]
    public void Plan_Procedure_SendsNothing()
    {
        var plan = OemTestRequestPlanner.Plan(Reset(new OemResetService { Id = "p", Name = "p", Method = "procedure" }));

        Assert.False(plan.CanStart);
        Assert.Contains("Manual procedure", plan.Reason);
    }

    // ---- view model on the simulator ----

    private static async Task<MainShellViewModel> CreateAsync()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"gse-onboard-run-{Guid.NewGuid():N}.db");
        var data = new DataServices(new DatabaseOptions { DatabasePath = dbPath });
        await data.InitializeAsync();
        return new MainShellViewModel(data, new DiagnosticAdapterFactory());
    }

    private static async Task ConnectSimulatorAsync(MainShellViewModel vm)
    {
        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.J1939, DiagnosticAdapterFactory.DefaultSeed);
        await adapter.ConnectAsync();
        typeof(MainShellViewModel)
            .GetField("_activeAdapter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(vm, adapter);
        vm.IsConnected = true;
    }

    private static void Select(MainShellViewModel vm, OnboardTestRow row)
    {
        var module = new OnboardModuleButton("SA 0x0B", "ABS", "ABS / Brakes", "", new[] { row });
        vm.SelectedOnboardModule = module;
        vm.SelectedOnboardTest = row;
    }

    [Fact]
    public async Task Start_OnSimulator_AfterConfirmation_SendsAndStopReturnsControl()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        var row = Actuator(Valve());
        Select(vm, row);
        OemTestPlan? shownPlan = null;
        vm.ConfirmOnboardTestAsync = (_, plan) => { shownPlan = plan; return Task.FromResult(true); };

        Assert.True(vm.CanStartOnboardTest);
        await vm.StartOnboardTestAsync();

        Assert.NotNull(shownPlan);
        Assert.True(vm.IsOnboardTestRunning);
        Assert.StartsWith("Started. SIMULATED", vm.OemOnboardTestResultText);
        Assert.Contains("6F123403", vm.OemOnboardTestResultText);
        Assert.False(vm.CanStartOnboardTest);
        Assert.Contains(vm.DiagnosticLog, e => e.Message.Contains("Onboard test 'Valve cycle' started (SIMULATED)"));

        await vm.StopOnboardTestAsync();

        Assert.False(vm.IsOnboardTestRunning);
        Assert.Contains("Stopped. SIMULATED", vm.OemOnboardTestResultText);
        Assert.Contains("6F123400", vm.OemOnboardTestResultText);
    }

    [Fact]
    public async Task Start_Cancelled_SendsNothing()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        Select(vm, Actuator(Valve()));
        vm.ConfirmOnboardTestAsync = (_, _) => Task.FromResult(false);

        await vm.StartOnboardTestAsync();

        Assert.False(vm.IsOnboardTestRunning);
        Assert.Contains("Nothing was sent", vm.OemOnboardTestResultText);
        Assert.DoesNotContain(vm.DiagnosticLog, e => e.Message.Contains("started (SIMULATED)"));
    }

    [Fact]
    public async Task Start_PackageWithoutCapability_RefusedByGate_BeforeAsking()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        Select(vm, Actuator(Valve(), Pkg with { Capabilities = new[] { "read_dtc" } }));
        var asked = false;
        vm.ConfirmOnboardTestAsync = (_, _) => { asked = true; return Task.FromResult(true); };

        await vm.StartOnboardTestAsync();

        Assert.False(asked);
        Assert.StartsWith("Refused by the safety gate", vm.OemOnboardTestResultText);
    }

    [Fact]
    public async Task Start_WithoutSafetyWarningOrPreconditions_RefusedByGate()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        Select(vm, Actuator(Valve() with { Preconditions = Array.Empty<string>() }));
        vm.ConfirmOnboardTestAsync = (_, _) => Task.FromResult(true);

        await vm.StartOnboardTestAsync();

        Assert.StartsWith("Refused by the safety gate", vm.OemOnboardTestResultText);
        Assert.False(vm.IsOnboardTestRunning);
    }

    [Fact]
    public async Task Start_NotConnected_SaysConnectFirst()
    {
        await using var vm = await CreateAsync();
        Select(vm, Actuator(Valve()));
        vm.ConfirmOnboardTestAsync = (_, _) => Task.FromResult(true);

        await vm.StartOnboardTestAsync();

        Assert.Contains("Connect to the vehicle first", vm.OemOnboardTestResultText);
    }

    [Fact]
    public async Task Reset_OnSimulator_HasNoStop()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        Select(vm, Reset(new OemResetService
        {
            Id = "r", Name = "Module reset", Method = "ecu_reset", ResetType = 1, Preconditions = new[] { "Key on." },
        }));
        vm.ConfirmOnboardTestAsync = (_, _) => Task.FromResult(true);

        await vm.StartOnboardTestAsync();

        Assert.Contains("module answered 5101", vm.OemOnboardTestResultText);
        Assert.False(vm.IsOnboardTestRunning);
    }

    [Fact]
    public async Task Disconnect_WhileRunning_ForgetsTheTest()
    {
        await using var vm = await CreateAsync();
        await ConnectSimulatorAsync(vm);
        Select(vm, Actuator(Valve()));
        vm.ConfirmOnboardTestAsync = (_, _) => Task.FromResult(true);
        await vm.StartOnboardTestAsync();

        vm.IsConnected = false;

        Assert.False(vm.IsOnboardTestRunning);
        Assert.Contains("Disconnected while 'Valve cycle' was running", vm.OemOnboardTestResultText);
    }

    [Fact]
    public void SelectingAnUnstartableTest_ExplainsWhy()
    {
        var plan = OemTestRequestPlanner.Plan(Actuator(Valve() with { Did = null }));
        Assert.Contains("SavvyCAN", plan.Reason);
    }

    [Fact]
    public void Plan_EmissionsRelated_NeverRuns()
    {
        var plan = OemTestRequestPlanner.Plan(Actuator(Valve() with { Description = "SCR dosing. Emissions-related (aftertreatment/EGR)." }));

        Assert.False(plan.CanStart);
        Assert.Contains("ADR-017 section 6", plan.Reason);
    }
}
