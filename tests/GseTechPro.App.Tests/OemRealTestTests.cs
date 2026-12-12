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
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Writes;
using GseTechPro.Oem;
using Microsoft.UI.Xaml;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// Module resets and actuator tests on a real vehicle (ADR-017), app side. The package is fake, and so is the adapter: it records what
/// the app asks the host for. The host's own checks are tested in WriteSessionTests (GseTechPro.Devices.Tests).
/// </summary>
public sealed class OemRealTestTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "gse-app-real-reset-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeHostAdapter _adapter = new();
    private DeviceWritePolicyState _policy = new(null, "Turned off.");

    public OemRealTestTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static OemEcu Ecu() => new()
    {
        Id = "ecu-a", Name = "Fake ECU", Protocols = new[] { ProtocolType.UDS },
        RequestId = 0x7E0, ResponseId = 0x7E8, AddressingConfidence = OemConfidence.Observed,
    };

    private static OemResetService Reset() => new()
    {
        Id = "r1", EcuId = "ecu-a", Name = "Fake reset", Purpose = "ecu_reset", Method = "ecu_reset", ResetType = 1,
        RequiredCapability = "reset_services", Confidence = OemConfidence.Source,
        SafetyWarningRefs = new[] { "sw-lockout-tagout" }, Preconditions = new[] { "Fake precondition." },
    };

    private static OemActuatorTest Actuator() => new()
    {
        Id = "a1", EcuId = "ecu-a", Name = "Fake valve", Method = "io_control", Did = 0x1234, MaxDurationSeconds = 20,
        ControlOptions = new[] { "short_term_adjustment" },
        Parameters = new[] { new OemServiceParameter { Name = "state", Type = "byte", Default = "1" } },
        RequiredCapability = "actuator_test", Confidence = OemConfidence.Source, SafetyWarningRefs = new[] { "sw-moving-machinery" },
    };

    private static OnboardTestRow ActuatorRow() => Row() with { Id = "a1", Name = "Fake valve", Reset = null, Actuator = Actuator() };

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    /// <summary>Opens the Onboard Test page with the fake actuator test started.</summary>
    private async Task StartActuatorAsync(MainShellViewModel vm)
    {
        Allow();
        _adapter.RunId = "run-1";
        vm.RealTestPollInterval = TimeSpan.FromMilliseconds(10);
        vm.ActiveSectionKey = MainShellViewModel.OemOnboardTestSectionKey;
        Connect(vm);
        vm.SelectedOnboardTest = ActuatorRow();
        vm.ConfirmRealTestAsync = (_, _) => Task.FromResult<IReadOnlyList<string>?>(Array.Empty<string>());
        Assert.True(vm.CanStartOnboardTest);
        await vm.StartOnboardTestAsync();
        Assert.Equal("actuators.json", _adapter.Sent!.Value.Record.Section);
        Assert.True(vm.IsOnboardTestRunning);
        Assert.True(vm.CanStopOnboardTest);
        Assert.False(vm.CanStartOnboardTest);
    }

    private string BuildPackage(OemResetService reset)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["ecus.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { Ecu() })),
            ["resets.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { reset })),
            ["actuators.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { Actuator() })),
        };
        var manifest = new OemPackageManifest
        {
            Id = "test.fake", Name = "Fake package", Version = SemanticVersion.Parse("0.1.0"), FormatVersion = 2, Tier = 3,
            EngineApiMin = SemanticVersion.Parse("1.0.0"), EngineApiMax = SemanticVersion.Parse("1.9.0"),
            Match = new OemMatchRules { Makes = new[] { "FakeMake" } }, Capabilities = new[] { "reset_services", "actuator_test" },
            Source = "Fake test data (not a real manual)", CoverageNote = "Fake",
            Files = files.Select(f => new OemFileEntry
            {
                Path = f.Key, Sha256 = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(), SizeBytes = f.Value.Length,
            }).ToArray(),
        };
        var path = Path.Combine(_temp, "fake.gseoem");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        files["manifest.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeManifest(manifest));
        foreach (var (name, data) in files)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write(data);
        }
        return path;
    }

    private sealed class Fixture(MainShellViewModel vm, OemPackageServices services) : IAsyncDisposable
    {
        public MainShellViewModel Vm => vm;
        public async ValueTask DisposeAsync()
        {
            await vm.DisposeAsync();
            services.Dispose();
        }
    }

    private async Task<Fixture> InstallAsync(OemResetService? reset = null)
    {
        var services = OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), Path.Combine(_temp, "oem"));
        var data = new DataServices(new DatabaseOptions { DatabasePath = Path.Combine(_temp, "test.db") });
        await data.InitializeAsync();
        var vm = new MainShellViewModel(data, new DiagnosticAdapterFactory(), oemPackages: services)
        {
            LoadWritePolicy = () => _policy,
            RunWritePolicyHelperAsync = _ => throw new InvalidOperationException("not expected"),
        };
        await vm.InstallOemPackageFromPathAsync(BuildPackage(reset ?? Reset()));
        Assert.Empty(vm.OemPackageErrors);
        return new Fixture(vm, services);
    }

    private OemRecordRef Reference()
    {
        var manifest = File.ReadAllBytes(Path.Combine(_temp, "oem", "test.fake", "0.1.0", "manifest.json"));
        return new OemRecordRef
        {
            PackageId = "test.fake", Version = "0.1.0", ManifestSha256 = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant(),
        };
    }

    private void Allow(params string[] capabilities) => _policy = new DeviceWritePolicyState(DeviceWritePolicyFile.Edit(null, "test.fake", new DeviceWritePolicyEntry
    {
        PackageId = "test.fake", Version = "0.1.0", ManifestSha256 = Reference().ManifestSha256, Capabilities = capabilities.Length > 0 ? capabilities : new[] { "reset_services", "actuator_test" },
    }), "");

    private static OnboardTestRow Row(OemResetService? reset = null) =>
        new OnboardTestRow("r1", "Fake reset", "", "", "", "", "Fake package", "") with
        {
            Reset = reset ?? Reset(), PackageEcu = Ecu(),
            Package = new OemPackageSession { PackageId = "test.fake", Version = SemanticVersion.Parse("0.1.0"), Capabilities = new[] { "reset_services", "actuator_test" } },
        };

    private void Connect(MainShellViewModel vm, IDiagnosticAdapter? adapter = null)
    {
        typeof(MainShellViewModel)
            .GetField("_activeAdapter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(vm, adapter ?? _adapter);
        vm.IsConnected = true;
    }

    [Fact]
    public async Task Off_UntilAnAdministratorAllowsIt()
    {
        await using var f = await InstallAsync();
        Connect(f.Vm);
        f.Vm.SelectedOnboardTest = Row();

        Assert.False(f.Vm.CanStartOnboardTest);
        Assert.Contains("Turned off.", f.Vm.OnboardTestPlanText);
        await f.Vm.StartOnboardTestAsync();
        Assert.Contains("Nothing was sent", f.Vm.OemOnboardTestResultText);
        Assert.Empty(_adapter.Calls);
    }

    [Fact]
    public async Task Allowed_PreparesConfirmsAndSendsOnce_WithAMatchingApproval()
    {
        await using var f = await InstallAsync();
        Allow();
        Connect(f.Vm);
        f.Vm.SelectedOnboardTest = Row();
        f.Vm.ConfirmRealTestAsync = (_, prepared) =>
        {
            Assert.Equal(new[] { "open", "prepare" }, _adapter.Calls);
            Assert.Equal("Warning text.", Assert.Single(prepared.Warnings));
            return Task.FromResult<IReadOnlyList<string>?>(new[] { "engine_state" });
        };

        Assert.True(f.Vm.CanStartOnboardTest);
        await f.Vm.StartOnboardTestAsync();

        Assert.Equal(new[] { "open", "prepare", "send", "close" }, _adapter.Calls);
        Assert.Equal(0x7E0u, _adapter.Addressing!.RequestId);
        var (record, payload, approval) = _adapter.Sent!.Value;
        Assert.Equal(Reference() with { Section = "resets.json", RecordId = "r1" }, record);
        Assert.Equal(record, approval.Record);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), approval.PayloadSha256);
        Assert.Equal(f.Vm.SelectedTechnician, approval.TechnicianId);
        Assert.InRange(approval.ExpiresUtc, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(WriteApproval.MaxValiditySeconds));
        Assert.Contains("answered 5101", f.Vm.OemOnboardTestResultText);
        Assert.Contains("answering again", f.Vm.OemOnboardTestResultText);
        Assert.Contains(f.Vm.DiagnosticLog, e => e.Message.Contains("audit-1"));
        Assert.False(f.Vm.IsOnboardTestSending);
    }

    [Fact]
    public async Task Cancelled_SendsNothing()
    {
        await using var f = await InstallAsync();
        Allow();
        Connect(f.Vm);
        f.Vm.SelectedOnboardTest = Row();
        f.Vm.ConfirmRealTestAsync = (_, _) => Task.FromResult<IReadOnlyList<string>?>(null);

        await f.Vm.StartOnboardTestAsync();

        Assert.Contains("Nothing was sent", f.Vm.OemOnboardTestResultText);
        Assert.Equal(new[] { "open", "prepare", "close" }, _adapter.Calls);
    }

    [Fact]
    public async Task Failure_SaysWhetherAnythingWasSent()
    {
        await using var f = await InstallAsync();
        Allow();
        Connect(f.Vm);
        f.Vm.SelectedOnboardTest = Row();
        f.Vm.ConfirmRealTestAsync = (_, _) => Task.FromResult<IReadOnlyList<string>?>(Array.Empty<string>());

        _adapter.SendError = new HostIpcException(HostErrorCodes.PreconditionFailed, "The engine is running.");
        await f.Vm.StartOnboardTestAsync();
        Assert.StartsWith("Not sent: The engine is running.", f.Vm.OemOnboardTestResultText);

        _adapter.SendError = new IOException("Pipe closed.");
        await f.Vm.StartOnboardTestAsync();
        Assert.Contains("not certain whether the module carried it out", f.Vm.OemOnboardTestResultText);
    }

    [Fact]
    public async Task MissingTimeLimit_AndUnknownAddressing_StayOffOnARealVehicle()
    {
        await using var f = await InstallAsync();
        Allow();
        Connect(f.Vm);

        f.Vm.SelectedOnboardTest = ActuatorRow() with { Actuator = Actuator() with { MaxDurationSeconds = null } };
        Assert.False(f.Vm.CanStartOnboardTest);
        Assert.Contains("no time limit", f.Vm.OnboardTestPlanText);

        f.Vm.SelectedOnboardTest = Row() with { PackageEcu = Ecu() with { AddressingConfidence = null } };
        Assert.False(f.Vm.CanStartOnboardTest);
        await f.Vm.StartOnboardTestAsync();
        Assert.Empty(_adapter.Calls);

        // The same row can still be tried on the simulator.
        f.Vm.IsConnected = false;
        Connect(f.Vm, new SimulatedDiagnosticAdapter(ProtocolType.J1939, DiagnosticAdapterFactory.DefaultSeed));
        Assert.True(f.Vm.CanStartOnboardTest);
    }

    [Theory]
    [InlineData(WriteOutcomes.Refused, null, "NRC $22")]
    [InlineData(WriteOutcomes.NoAnswer, false, "not certain whether it carried out the request. It has not answered since")]
    [InlineData(WriteOutcomes.Accepted, false, "It has not answered since")]
    public void ResultText_SaysWhatIsKnown(string outcome, bool? back, string expected) =>
        Assert.Contains(expected, MainShellViewModel.RealTestResultText(new SendWriteResult
        {
            Outcome = outcome, EcuAnsweredAfterwards = back, DataBase64 = "UQE=",
            Negative = outcome == WriteOutcomes.Refused ? new DiagnosticNegativeResponse { ServiceId = 0x11, Nrc = 0x22, Name = "conditionsNotCorrect" } : null,
        }));

    // ---------- running actuator test ----------

    [Fact]
    public async Task ActuatorTest_ShowsTheTimeLeft_AndStops()
    {
        await using var f = await InstallAsync();
        await StartActuatorAsync(f.Vm);
        await UntilAsync(() => f.Vm.OnboardTestRunningText.Contains("stops by itself in 12 s"));

        await f.Vm.StopOnboardTestAsync();

        Assert.False(f.Vm.IsOnboardTestRunning);
        Assert.Equal("", f.Vm.OnboardTestRunningText);
        Assert.Equal("Stopped. The module confirmed it.", f.Vm.OemOnboardTestResultText);
        Assert.Single(_adapter.Calls, c => c == "stop");
    }

    [Fact]
    public async Task ActuatorTest_EndedByTheHost_IsShown()
    {
        await using var f = await InstallAsync();
        await StartActuatorAsync(f.Vm);

        _adapter.End = new WriteRunEnd { Reason = WriteEndReasons.TimeLimit, Outcome = WriteOutcomes.NoAnswer };
        await UntilAsync(() => !f.Vm.IsOnboardTestRunning);

        Assert.Contains("time limit", f.Vm.OemOnboardTestResultText);
        Assert.Contains("did NOT confirm the stop", f.Vm.OemOnboardTestResultText);
    }

    [Fact]
    public async Task ActuatorTest_FailedStop_CanBePressedAgain()
    {
        await using var f = await InstallAsync();
        await StartActuatorAsync(f.Vm);
        _adapter.StopError = new TimeoutException("No answer.");

        await f.Vm.StopOnboardTestAsync();
        Assert.True(f.Vm.CanStopOnboardTest);
        Assert.Contains("Press Stop Test again", f.Vm.OemOnboardTestResultText);

        _adapter.StopError = null;
        await f.Vm.StopOnboardTestAsync();
        Assert.False(f.Vm.IsOnboardTestRunning);
    }

    [Fact]
    public async Task ActuatorTest_StopsWhenLeavingThePage_AndOnDisconnect()
    {
        await using var f = await InstallAsync();
        await StartActuatorAsync(f.Vm);
        f.Vm.ActiveSectionKey = "Diagnostics";
        await UntilAsync(() => !f.Vm.IsOnboardTestRunning);
        Assert.Contains("stop", _adapter.Calls);

        await StartActuatorAsync(f.Vm);
        f.Vm.IsConnected = false;
        Assert.False(f.Vm.IsOnboardTestRunning);
        Assert.Contains("stop request by itself", f.Vm.OemOnboardTestResultText);
    }

    // ---------- administrator switches ----------

    [Fact]
    public async Task PackagePage_FlippingOneSwitch_KeepsTheOther()
    {
        await using var f = await InstallAsync();
        Allow("reset_services");
        string[]? asked = null;
        f.Vm.RunWritePolicyHelperAsync = args =>
        {
            asked = args;
            var (_, entry, _) = WritePolicyArguments.Parse(args);
            if (entry is null) _policy = new DeviceWritePolicyState(null, "Turned off."); else Allow(entry.Capabilities.ToArray());
            return Task.FromResult(0);
        };
        f.Vm.SelectedOemPackage = Assert.Single(f.Vm.InstalledOemPackages);
        await f.Vm.LoadOemPackageDetailsAsync(f.Vm.SelectedOemPackage);
        Assert.True(f.Vm.ResetSwitch.IsAllowed);
        Assert.False(f.Vm.ActuatorSwitch.IsAllowed);

        await f.Vm.ChangeActuatorPolicyAsync();
        Assert.Equal(new[] { "reset_services", "actuator_test" }, WritePolicyArguments.Parse(asked!).Entry!.Capabilities);
        Assert.True(f.Vm.ActuatorSwitch.IsAllowed);

        await f.Vm.ChangeResetPolicyAsync();
        Assert.Equal(new[] { "actuator_test" }, WritePolicyArguments.Parse(asked!).Entry!.Capabilities);
        await f.Vm.ChangeActuatorPolicyAsync();
        Assert.Contains("--revoke-writes", asked!);
        Assert.False(f.Vm.ActuatorSwitch.IsAllowed);
    }

    [Fact]
    public async Task PackagePage_OffersTheSwitch_AndPassesTheExactPackageToTheHelper()
    {
        await using var f = await InstallAsync();
        string[]? asked = null;
        f.Vm.RunWritePolicyHelperAsync = args => { asked = args; Allow(); return Task.FromResult(0); };
        f.Vm.SelectedOemPackage = Assert.Single(f.Vm.InstalledOemPackages);
        await f.Vm.LoadOemPackageDetailsAsync(f.Vm.SelectedOemPackage);

        Assert.Equal(Visibility.Visible, f.Vm.ResetSwitch.Visibility);
        Assert.Contains("off", f.Vm.ResetSwitch.Text);
        await f.Vm.ChangeResetPolicyAsync();

        var (package, entry, error) = WritePolicyArguments.Parse(asked!);
        Assert.Null(error);
        Assert.Equal(("test.fake", "0.1.0", Reference().ManifestSha256), (package, entry!.Version, entry.ManifestSha256));
        Assert.Contains("allowed", f.Vm.ResetSwitch.Text);
        Assert.Equal("Stop allowing resets", f.Vm.ResetSwitch.ButtonText);

        f.Vm.RunWritePolicyHelperAsync = _ => throw new System.ComponentModel.Win32Exception(1223); // UAC prompt declined
        await f.Vm.ChangeResetPolicyAsync();
        Assert.Contains("not changed", f.Vm.OemPackagesStatusMessage);
        Assert.True(f.Vm.ResetSwitch.CanChange);
    }

    [Fact]
    public async Task PackagePage_HidesTheSwitch_WhenNoResetCouldRun()
    {
        await using var f = await InstallAsync(Reset() with { ResetType = null });
        f.Vm.SelectedOemPackage = Assert.Single(f.Vm.InstalledOemPackages);
        await f.Vm.LoadOemPackageDetailsAsync(f.Vm.SelectedOemPackage);

        Assert.Equal(Visibility.Collapsed, f.Vm.ResetSwitch.Visibility);
    }

    [Fact]
    public async Task HostReader_UsesTheStoresLayout_AndReadsAnInstalledPackage()
    {
        Assert.Equal(OemPackageLayout.ManifestFile, InstalledRecordReader.ManifestFile);
        Assert.Equal(OemPackageLayout.EcusFile, InstalledRecordReader.EcusFile);
        Assert.Equal(OemPackageLayout.ResetsFile, DeviceWriteRules.ResetsSection);
        Assert.Equal(OemPackageServices.RootEnvironmentVariable, InstalledRecordReader.RootEnvironmentVariable);

        await using var f = await InstallAsync();
        var installed = new InstalledRecordReader(Path.Combine(_temp, "oem"))
            .Read(Reference() with { Section = "resets.json", RecordId = "r1" });
        Assert.Equal("Fake reset", installed.Name);
        Assert.Equal(0x7E0u, installed.Ecu!.RequestId);
    }

    // ---------- fakes ----------

    private sealed class EmptyCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<VehicleYear> GetYears() => Array.Empty<VehicleYear>();
        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) => Array.Empty<VehicleMake>();
        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null) => Array.Empty<VehicleModel>();
    }

    private sealed class FakeHostAdapter : IDiagnosticAdapter, IRawDiagnosticChannel, IDeviceWriteClient
    {
        public List<string> Calls { get; } = new();
        public DiagnosticChannelAddressing? Addressing { get; private set; }
        public (OemRecordRef Record, byte[] Payload, WriteApproval Approval)? Sent { get; private set; }
        public Exception? SendError { get; set; }

        public Task<DiagnosticChannelHandle> OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
        {
            Calls.Add("open");
            Addressing = addressing;
            return Task.FromResult(new DiagnosticChannelHandle { ChannelId = "c1", Protocol = ProtocolType.UDS });
        }

        public Task<RawDiagnosticResponse> SendRequestAsync(DiagnosticChannelHandle channel, byte[] requestPayload, int timeoutMs = 3000, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The raw channel is read-only and must not be used.");

        public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default)
        {
            Calls.Add("close");
            return Task.CompletedTask;
        }

        public Task<PrepareWriteResult> PrepareWriteAsync(DiagnosticChannelHandle channel, OemRecordRef record, CancellationToken cancellationToken = default)
        {
            Calls.Add("prepare");
            return Task.FromResult(new PrepareWriteResult { PayloadBase64 = "EQE=", Warnings = new[] { "Warning text." } });
        }

        public Task<SendWriteResult> SendWriteAsync(DiagnosticChannelHandle channel, OemRecordRef record, byte[] payload, WriteApproval approval, CancellationToken cancellationToken = default)
        {
            Calls.Add("send");
            if (SendError is not null)
                throw SendError;
            Sent = (record, payload, approval);
            return Task.FromResult(new SendWriteResult
            {
                Outcome = WriteOutcomes.Accepted, DataBase64 = "UQE=", EcuAnsweredAfterwards = true, AuditId = "audit-1", RunId = RunId,
            });
        }

        public string? RunId { get; set; }
        public WriteRunEnd? End { get; set; }
        public Exception? StopError { get; set; }

        public Task<WriteRunStatus> GetWriteStatusAsync(string runId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new WriteRunStatus { SecondsLeft = 12, End = End });

        public Task<WriteRunStatus> StopWriteAsync(string runId, CancellationToken cancellationToken = default)
        {
            Calls.Add("stop");
            if (StopError is not null)
                throw StopError;
            return Task.FromResult(new WriteRunStatus { End = new WriteRunEnd { Reason = WriteEndReasons.Technician, Outcome = WriteOutcomes.Accepted } });
        }

        public string Name => "Fake host";
        public bool IsConnected => true;
        public bool IsSimulated => false;
        public IReadOnlyList<ProtocolType> SupportedProtocols => new[] { ProtocolType.UDS };
#pragma warning disable CS0067
        public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new VehicleInfo());
        public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PidValue>>(Array.Empty<PidValue>());
        public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DtcReadout>>(Array.Empty<DtcReadout>());
        public Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) => Task.FromResult<FreezeFrameData?>(null);
    }
}
