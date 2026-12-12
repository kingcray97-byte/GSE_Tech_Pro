using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Writes;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// ADR-017 write path (resets, routines, actuator tests): every gate is checked by the host, and a refused write sends nothing. The
/// package is a real folder on disk and the ECU is a fake that records every request it gets.
/// </summary>
public sealed class WriteSessionTests : IDisposable
{
    private static readonly byte[] Reset = { 0x11, 0x01 };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gse-writes-{Guid.NewGuid():N}");
    private readonly FakeEcuAdapter _adapter = new();
    private readonly TestClock _clock = new();
    private DeviceWritePolicyState _policy = new(null, "off");

    private string AuditPath => Path.Combine(_root, "audit", "device-writes.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ---------- fixture ----------

    private static OemEcu Ecu() => new()
    {
        Id = "ecm", Name = "Engine", Protocols = new[] { ProtocolType.UDS },
        RequestId = 0x7E0, ResponseId = 0x7E8, AddressingConfidence = OemConfidence.Observed,
    };

    private static OemResetService Record() => new()
    {
        Id = "r1", EcuId = "ecm", Name = "Module reset", Method = "ecu_reset", ResetType = 1,
        RequiredCapability = "reset_services", Confidence = OemConfidence.Source,
        SafetyWarningRefs = new[] { "sw-lockout-tagout" }, Preconditions = new[] { "Key on." },
    };

    /// <summary>Fake actuator test: DID and state exist only to exercise the request shape.</summary>
    private static OemActuatorTest Actuator() => new()
    {
        Id = "a1", EcuId = "ecm", Name = "Valve", Method = "io_control", Did = 0x1234,
        ControlOptions = new[] { "return_control_to_ecu", "short_term_adjustment" },
        Parameters = new[] { new OemServiceParameter { Name = "state", Type = "byte", Default = "1" } },
        MaxDurationSeconds = 30, RequiredCapability = "actuator_test", Confidence = OemConfidence.Source,
        SafetyWarningRefs = new[] { "sw-moving-machinery" },
    };

    private static readonly byte[] ValveStart = { 0x2F, 0x12, 0x34, 0x03, 0x01 };
    private const string ValveStop = "2F123400";

    private async Task<SendWriteResult> StartAsync(WriteSession session, OemRecordRef record, byte[] payload)
    {
        var prepared = await session.PrepareAsync(_adapter, Channel(), record);
        Assert.Equal(payload, Convert.FromBase64String(prepared.PayloadBase64));
        return await session.SendAsync(_adapter, Channel(), Request(record, prepared.Checklist.Select(i => i.Id), payload));
    }

    private static async Task<WriteRunEnd> WaitForEndAsync(WriteSession session, string runId)
    {
        for (var i = 0; i < 500; i++)
        {
            if (session.GetStatus(runId).End is { } end)
                return end;
            await Task.Delay(20);
        }

        throw new TimeoutException("The run did not end.");
    }

    private static DiagnosticChannelAddressing Channel() => new()
    {
        Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8,
    };

    /// <summary>Installs a package on disk, allows it in the policy, and returns a reference to its reset.</summary>
    private OemRecordRef Install(
        OemResetService? reset = null, OemEcu? ecu = null, bool allow = true, string[]? capabilities = null, OemActuatorTest? actuator = null)
    {
        var folder = Path.Combine(_root, "oem", "test-pkg", "1.0.0");
        Directory.CreateDirectory(folder);
        var resets = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { reset ?? Record() }));
        var ecus = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { ecu ?? Ecu() }));
        File.WriteAllBytes(Path.Combine(folder, "resets.json"), resets);
        File.WriteAllBytes(Path.Combine(folder, "ecus.json"), ecus);
        var actuators = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { actuator ?? Actuator() }));
        File.WriteAllBytes(Path.Combine(folder, "actuators.json"), actuators);
        var manifest = Encoding.UTF8.GetBytes(OemPackageJson.SerializeManifest(new OemPackageManifest
        {
            Id = "test-pkg", Name = "Test", Version = SemanticVersion.Parse("1.0.0"),
            Capabilities = capabilities ?? new[] { "reset_services", "actuator_test" },
            Files = new[]
            {
                new OemFileEntry { Path = "actuators.json", Sha256 = Sha(actuators), SizeBytes = actuators.Length },
                new OemFileEntry { Path = "resets.json", Sha256 = Sha(resets), SizeBytes = resets.Length },
                new OemFileEntry { Path = "ecus.json", Sha256 = Sha(ecus), SizeBytes = ecus.Length },
            },
        }));
        File.WriteAllBytes(Path.Combine(folder, "manifest.json"), manifest);
        File.WriteAllText(Path.Combine(_root, "oem", "test-pkg", "state.json"), "{\"active\":\"1.0.0\",\"previous\":null}");

        var record = new OemRecordRef
        {
            PackageId = "test-pkg", Version = "1.0.0", ManifestSha256 = Sha(manifest),
            Section = actuator is null ? "resets.json" : "actuators.json", RecordId = actuator is null ? "r1" : "a1",
        };
        if (allow)
            _policy = new DeviceWritePolicyState(DeviceWritePolicyFile.Edit(null, "test-pkg", Entry(record)), "");
        return record;
    }

    private static DeviceWritePolicyEntry Entry(OemRecordRef record) => new()
    {
        PackageId = record.PackageId, Version = record.Version, ManifestSha256 = record.ManifestSha256,
        Capabilities = new[] { "reset_services", "actuator_test" },
    };

    private WriteSessionOptions Options() => new()
    {
        LoadPolicy = () => _policy,
        ReadRecord = record => new InstalledRecordReader(Path.Combine(_root, "oem")).Read(record),
        Audit = new DeviceWriteAudit(AuditPath),
        Time = _clock,
        RecoveryTimeout = TimeSpan.Zero,
        RecoveryPollInterval = TimeSpan.FromMilliseconds(1),
        KeepAliveInterval = TimeSpan.FromMilliseconds(20),
    };

    private WriteSession Session() => new(Options());

    private SendWriteParams Request(OemRecordRef record, IEnumerable<string> ticked, byte[]? payload = null, int validSeconds = 20) => new()
    {
        ChannelId = "c", Record = record, PayloadBase64 = Convert.ToBase64String(payload ?? Reset),
        Approval = new WriteApproval
        {
            Nonce = Guid.NewGuid().ToString("N"), ExpiresUtc = _clock.Now.AddSeconds(validSeconds), TechnicianId = "T1",
            PayloadSha256 = Sha(payload ?? Reset), Record = record, PreconditionsAcknowledged = ticked.ToArray(),
        },
    };

    private async Task<SendWriteParams> ApprovedAsync(WriteSession session, OemRecordRef record)
    {
        var prepared = await session.PrepareAsync(_adapter, Channel(), record);
        return Request(record, prepared.Checklist.Select(i => i.Id));
    }

    private async Task AssertRefusedAsync(OemRecordRef record, string check, DiagnosticChannelAddressing? channel = null)
    {
        var session = Session();
        var prepare = await Assert.ThrowsAsync<HostIpcException>(() => session.PrepareAsync(_adapter, channel ?? Channel(), record));
        var send = await Assert.ThrowsAsync<HostIpcException>(() =>
            session.SendAsync(_adapter, channel ?? Channel(), Request(record, Array.Empty<string>())));

        Assert.Equal((HostErrorCodes.PolicyRefused, check), (prepare.Code, prepare.Detail));
        Assert.Equal((HostErrorCodes.PolicyRefused, check), (send.Code, send.Detail));
        Assert.Empty(_adapter.Sent);
        Assert.Contains("\"event\":\"refused\"", File.ReadAllText(AuditPath));
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---------- allowed ----------

    [Fact]
    public async Task Approved_SendsTheRecordOnce_WaitsForTheEcu_AndAuditsBothSides()
    {
        var record = Install();
        var session = Session();
        var prepared = await session.PrepareAsync(_adapter, Channel(), record);
        Assert.Empty(_adapter.Sent);
        Assert.Equal(Reset, Convert.FromBase64String(prepared.PayloadBase64));
        Assert.NotEmpty(Assert.Single(prepared.Warnings));
        Assert.Contains(prepared.Checklist, i => i.Text == "Key on.");
        Assert.Equal("1FTRX12W74NC11408", prepared.Vin);

        var result = await session.SendAsync(_adapter, Channel(), Request(record, prepared.Checklist.Select(i => i.Id)));

        Assert.Equal(WriteOutcomes.Accepted, result.Outcome);
        Assert.True(result.EcuAnsweredAfterwards);
        Assert.Equal(new[] { "1101", "3E00" }, _adapter.Sent);
        var lines = File.ReadAllLines(AuditPath);
        Assert.Equal(2, lines.Length);
        Assert.Contains("\"event\":\"sending\"", lines[0]);
        Assert.Contains("\"technician_id\":\"T1\"", lines[0]);
        Assert.Contains("1FTRX12W74NC11408", lines[0]);
        Assert.Contains("\"outcome\":\"accepted\"", lines[1]);
        Assert.All(lines, l => Assert.Contains(result.AuditId, l));
    }

    [Fact]
    public async Task Session_IsEnteredFirst_AndItsRefusalStopsTheReset()
    {
        var record = Install(Record() with { Session = 3 });
        var session = Session();
        await session.SendAsync(_adapter, Channel(), await ApprovedAsync(session, record));
        Assert.Equal(new[] { "1003", "1101", "3E00" }, _adapter.Sent);

        _adapter.Sent.Clear();
        _adapter.Answer = _ => Nrc(0x10, 0x22);
        var refused = await session.SendAsync(_adapter, Channel(), await ApprovedAsync(session, record));
        Assert.Equal(WriteOutcomes.Refused, refused.Outcome);
        Assert.Equal(new[] { "1003" }, _adapter.Sent);

        _adapter.Sent.Clear();
        _adapter.Answer = _ => throw new TimeoutException();
        var request = await ApprovedAsync(session, record);
        var silent = await Assert.ThrowsAsync<HostIpcException>(() => session.SendAsync(_adapter, Channel(), request));
        Assert.Equal((HostErrorCodes.PreconditionFailed, DeviceWriteChecks.Session), (silent.Code, silent.Detail));
        Assert.Equal(new[] { "1003" }, _adapter.Sent);
    }

    [Theory]
    [InlineData(0x22)]
    [InlineData(0x33)]
    public async Task EcuRefusal_IsReported_AndNotRetried(int nrc)
    {
        var record = Install();
        var session = Session();
        _adapter.Answer = _ => Nrc(0x11, (byte)nrc);

        var result = await session.SendAsync(_adapter, Channel(), await ApprovedAsync(session, record));

        Assert.Equal(WriteOutcomes.Refused, result.Outcome);
        Assert.Equal(nrc, result.Negative!.Nrc);
        Assert.Equal(new[] { "1101" }, _adapter.Sent);
    }

    [Fact]
    public async Task NoAnswer_IsUnknown_NotRetried_AndEcuStillDownIsReported()
    {
        var record = Install();
        var session = Session();
        _adapter.Answer = _ => throw new TimeoutException();

        var result = await session.SendAsync(_adapter, Channel(), await ApprovedAsync(session, record));

        Assert.Equal(WriteOutcomes.NoAnswer, result.Outcome);
        Assert.False(result.EcuAnsweredAfterwards);
        Assert.Single(_adapter.Sent, s => s == "1101");
    }

    // ---------- policy and package ----------

    [Fact]
    public async Task NoPolicy_OrAnotherPackageVersion_IsRefused()
    {
        var record = Install(allow: false);
        await AssertRefusedAsync(record, DeviceWriteChecks.AdminPolicy);

        _policy = new DeviceWritePolicyState(
            DeviceWritePolicyFile.Edit(null, "test-pkg", Entry(record) with { ManifestSha256 = new string('0', 64) }), "");
        await AssertRefusedAsync(record, DeviceWriteChecks.AdminPolicy);
    }

    [Fact]
    public async Task ChangedPackageFiles_AreRefused()
    {
        var record = Install();
        var folder = Path.Combine(_root, "oem", "test-pkg", "1.0.0");

        File.AppendAllText(Path.Combine(folder, "resets.json"), " ");
        await AssertRefusedAsync(record, DeviceWriteChecks.Package);

        Install();
        File.AppendAllText(Path.Combine(folder, "ecus.json"), " ");
        await AssertRefusedAsync(record, DeviceWriteChecks.Package);

        Install();
        File.AppendAllText(Path.Combine(folder, "manifest.json"), " ");
        await AssertRefusedAsync(record, DeviceWriteChecks.Package);
    }

    [Fact]
    public void Reader_RefusesOtherSections_Paths_AndInactiveVersions()
    {
        var record = Install();
        var reader = new InstalledRecordReader(Path.Combine(_root, "oem"));
        foreach (var bad in new[]
        {
            record with { Section = "coding.json" }, record with { Section = "actuators.json" }, record with { PackageId = "..\\test-pkg" }, record with { PackageId = "..", Version = "oem" },
            record with { Version = "2.0.0" }, record with { RecordId = "other" },
        })
            Assert.Equal(DeviceWriteChecks.Package, Assert.Throws<HostIpcException>(() => reader.Read(bad)).Detail);
    }

    public static TheoryData<string, OemResetService> BadRecords() => new()
    {
        { DeviceWriteChecks.Identifier, Record() with { Method = "routine" } },
        { DeviceWriteChecks.Duration, Record() with { Method = "routine", RoutineId = 1, Session = 3 } },
        { DeviceWriteChecks.Emissions, Record() with { Method = "routine", RoutineId = 1, Purpose = "regeneration" } },
        { DeviceWriteChecks.Method, Record() with { Method = "did_write", Did = 1, DataHex = "00" } },
        { DeviceWriteChecks.Method, Record() with { Method = "procedure" } },
        { DeviceWriteChecks.Identifier, Record() with { ResetType = null } },
        { DeviceWriteChecks.Identifier, Record() with { ResetType = 0 } },
        { DeviceWriteChecks.Identifier, Record() with { ResetType = 0x81 } },
        { DeviceWriteChecks.Session, Record() with { Session = 2 } },
        { DeviceWriteChecks.SecurityAccess, Record() with { RequiresSecurityAccess = true } },
        { DeviceWriteChecks.Emissions, Record() with { EmissionsRelated = true } },
        { DeviceWriteChecks.Emissions, Record() with { Description = "Emissions-related (SCR)." } },
        { DeviceWriteChecks.Confidence, Record() with { Confidence = OemConfidence.Derived } },
        { DeviceWriteChecks.Confidence, Record() with { Confidence = OemConfidence.Unverified } },
        { DeviceWriteChecks.SafetyWarning, Record() with { SafetyWarningRefs = Array.Empty<string>() } },
        { DeviceWriteChecks.SafetyWarning, Record() with { SafetyWarningRefs = new[] { "no-such-warning" } } },
        { DeviceWriteChecks.Capability, Record() with { RequiredCapability = "actuator_test" } },
        { DeviceWriteChecks.Addressing, Record() with { EcuId = "other" } },
    };

    [Theory]
    [MemberData(nameof(BadRecords))]
    public async Task RecordThatMayNotRun_IsRefused(string check, OemResetService reset) =>
        await AssertRefusedAsync(Install(reset), check);

    [Fact]
    public async Task ManifestWithoutTheCapability_IsRefused() =>
        await AssertRefusedAsync(Install(capabilities: new[] { "read_dtc" }), DeviceWriteChecks.Capability);

    [Fact]
    public async Task UntrustedOrMissingOrBroadcastAddressing_IsRefused()
    {
        foreach (var ecu in new[]
        {
            Ecu() with { AddressingConfidence = null }, Ecu() with { AddressingConfidence = OemConfidence.Derived },
            Ecu() with { ResponseId = null }, Ecu() with { RequestId = 0x7DF },
            Ecu() with { IsExtended = true, RequestId = 0x18DB33F1, ResponseId = 0x18DAF110 },
        })
            await AssertRefusedAsync(Install(ecu: ecu), DeviceWriteChecks.Addressing);
    }

    [Fact]
    public async Task ChannelToAnotherModule_IsRefused()
    {
        var record = Install();
        await AssertRefusedAsync(record, DeviceWriteChecks.Channel, Channel() with { RequestId = 0x7E1 });
        await AssertRefusedAsync(record, DeviceWriteChecks.Channel, Channel() with { RequestId = null, ResponseId = null });
        await AssertRefusedAsync(record, DeviceWriteChecks.Channel, Channel() with { IsExtended = true });
    }

    // ---------- routines and actuator tests ----------

    [Fact]
    public async Task RoutineReset_WithoutALimit_IsStartedOnce_AndNotFollowed()
    {
        var record = Install(Record() with { Method = "routine", RoutineId = 0x0203, ResetType = null });
        var result = await StartAsync(Session(), record, new byte[] { 0x31, 0x01, 0x02, 0x03 });

        Assert.Equal(WriteOutcomes.Accepted, result.Outcome);
        Assert.Null(result.RunId);
        Assert.Equal(new[] { "31010203", "3E00" }, _adapter.Sent);
    }

    [Fact]
    public async Task RoutineReset_WithASessionAndALimit_IsKeptAlive_AndStopped()
    {
        var record = Install(Record() with { Method = "routine", RoutineId = 0x0203, ResetType = null, Session = 3, MaxDurationSeconds = 30 });
        var session = Session();
        var result = await StartAsync(session, record, new byte[] { 0x31, 0x01, 0x02, 0x03 });
        var status = await session.StopAsync(result.RunId!);

        Assert.Equal(WriteOutcomes.Accepted, status.End!.Outcome);
        Assert.Equal(new[] { "1003", "31010203" }, _adapter.Sent.Take(2));
        Assert.Equal("31020203", _adapter.Sent[^1]);
    }

    [Fact]
    public async Task ActuatorTest_RunsUntilStopped_AndReturnsControlOnce()
    {
        var record = Install(actuator: Actuator());
        var session = Session();
        var prepared = await session.PrepareAsync(_adapter, Channel(), record);
        Assert.Equal(30, prepared.MaxDurationSeconds);
        Assert.Contains(prepared.Checklist, i => i.Id == "clear_of_parts");

        var result = await StartAsync(session, record, ValveStart);
        Assert.Equal(WriteOutcomes.Accepted, result.Outcome);
        Assert.InRange(session.GetStatus(result.RunId!).SecondsLeft, 25, 30);
        await Task.Delay(100);
        var busy = await Assert.ThrowsAsync<HostIpcException>(() => session.PrepareAsync(_adapter, Channel(), record));
        Assert.Equal(HostErrorCodes.PreconditionFailed, busy.Code);

        var first = await session.StopAsync(result.RunId!);
        var again = await session.StopAsync(result.RunId!);

        Assert.Equal((WriteEndReasons.Technician, WriteOutcomes.Accepted), (first.End!.Reason, first.End.Outcome));
        Assert.Equal(first.End, again.End);
        Assert.Contains("3E00", _adapter.Sent);
        Assert.Single(_adapter.Sent, s => s == ValveStop);
        Assert.Equal(ValveStop, _adapter.Sent[^1]);
        Assert.Contains("\"event\":\"ended\"", File.ReadAllLines(AuditPath)[^1]);
        Assert.Throws<HostIpcException>(() => session.GetStatus("other"));
    }

    [Fact]
    public async Task ActuatorTest_IsStoppedAtTheTimeLimit()
    {
        var session = Session();
        var result = await StartAsync(session, Install(actuator: Actuator() with { MaxDurationSeconds = 1 }), ValveStart);

        var end = await WaitForEndAsync(session, result.RunId!);

        Assert.Equal((WriteEndReasons.TimeLimit, WriteOutcomes.Accepted), (end.Reason, end.Outcome));
        Assert.Equal(ValveStop, _adapter.Sent[^1]);
    }

    [Fact]
    public async Task ActuatorTest_IsStopped_WhenTheModuleGoesSilent_AndTheStopIsRepeated()
    {
        var session = Session();
        var result = await StartAsync(session, Install(actuator: Actuator()), ValveStart);
        _adapter.Answer = _ => throw new TimeoutException();

        var end = await WaitForEndAsync(session, result.RunId!);

        Assert.Equal((WriteEndReasons.NoContact, WriteOutcomes.NoAnswer), (end.Reason, end.Outcome));
        Assert.Equal(3, _adapter.Sent.Count(s => s == ValveStop));
    }

    [Fact]
    public async Task ActuatorTest_WithAnUncertainStart_IsStoppedAtOnce()
    {
        var session = Session();
        var record = Install(actuator: Actuator());
        _adapter.Answer = p => p[0] == 0x2F && p[3] == 0x03 ? throw new TimeoutException() : new RawDiagnosticResponse { Data = new byte[] { 0x6F, 0x12, 0x34, 0x00 } };

        var result = await StartAsync(session, record, ValveStart);

        Assert.Equal(WriteOutcomes.NoAnswer, result.Outcome);
        Assert.Null(result.RunId);
        Assert.Equal((WriteEndReasons.StartUncertain, WriteOutcomes.Accepted), (result.End!.Reason, result.End.Outcome));
        Assert.Equal(new[] { "2F12340301", ValveStop }, _adapter.Sent);

        // A transport error leaves the same doubt.
        _adapter.Sent.Clear();
        _adapter.Answer = p => p[0] == 0x2F && p[3] == 0x03 ? throw new IOException("bus") : new RawDiagnosticResponse { Data = new byte[] { 0x6F, 0x12, 0x34, 0x00 } };
        await Assert.ThrowsAsync<IOException>(() => StartAsync(session, record, ValveStart));
        Assert.Equal(new[] { "2F12340301", ValveStop }, _adapter.Sent);
    }

    [Fact]
    public async Task ActuatorTest_RefusedByTheModule_LeavesNothingRunning()
    {
        var session = Session();
        _adapter.Answer = _ => Nrc(0x2F, 0x22);
        var result = await StartAsync(session, Install(actuator: Actuator()), ValveStart);

        Assert.Equal(WriteOutcomes.Refused, result.Outcome);
        Assert.Null(result.RunId);
        Assert.Equal(new[] { "2F12340301" }, _adapter.Sent);
    }

    public static TheoryData<string, OemActuatorTest> BadActuators() => new()
    {
        { DeviceWriteChecks.Duration, Actuator() with { MaxDurationSeconds = null } },
        { DeviceWriteChecks.Duration, Actuator() with { MaxDurationSeconds = 0 } },
        { DeviceWriteChecks.Identifier, Actuator() with { Did = null } },
        { DeviceWriteChecks.Identifier, Actuator() with { ControlOptions = new[] { "return_control_to_ecu" } } },
        { DeviceWriteChecks.Identifier, Actuator() with { Parameters = Array.Empty<OemServiceParameter>() } },
        { DeviceWriteChecks.Identifier, Actuator() with { Parameters = new[] { new OemServiceParameter { Name = "state", Type = "byte" } } } },
        { DeviceWriteChecks.Identifier, Actuator() with { Method = "routine", Did = null } },
        { DeviceWriteChecks.Emissions, Actuator() with { EmissionsRelated = true } },
        { DeviceWriteChecks.SecurityAccess, Actuator() with { RequiresSecurityAccess = true } },
        { DeviceWriteChecks.Session, Actuator() with { Session = 2 } },
        { DeviceWriteChecks.Confidence, Actuator() with { Confidence = OemConfidence.Derived } },
        { DeviceWriteChecks.SafetyWarning, Actuator() with { SafetyWarningRefs = Array.Empty<string>() } },
        { DeviceWriteChecks.Capability, Actuator() with { RequiredCapability = "reset_services" } },
    };

    [Theory]
    [MemberData(nameof(BadActuators))]
    public async Task ActuatorTestThatMayNotRun_IsRefused(string check, OemActuatorTest test) =>
        await AssertRefusedAsync(Install(actuator: test), check);

    [Fact]
    public async Task AllowingResets_DoesNotAllowActuatorTests()
    {
        var record = Install(actuator: Actuator());
        _policy = new DeviceWritePolicyState(
            DeviceWritePolicyFile.Edit(null, "test-pkg", Entry(record) with { Capabilities = new[] { "reset_services" } }), "");
        await AssertRefusedAsync(record, DeviceWriteChecks.AdminPolicy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActuatorTest_IsStopped_WhenTheAppDisconnectsOrDies(bool dies)
    {
        var record = Install(actuator: Actuator());
        var (pipe, token) = HostProcess.GenerateSessionIdentity();
        using var cts = new CancellationTokenSource();
        var server = new HostServer(pipe, token, new Provider(_adapter), Options() with { Time = TimeProvider.System }).RunAsync(cts.Token);
        try
        {
            var connection = await HostConnection.ConnectAsync(pipe, token);
            var adapter = new HostDiagnosticAdapter(connection, Provider.Device, ProtocolType.UDS);
            await adapter.ConnectAsync();
            var writes = (IDeviceWriteClient)adapter;
            var handle = await ((IRawDiagnosticChannel)adapter).OpenChannelAsync(Channel());
            var prepared = await writes.PrepareWriteAsync(handle, record);
            var approval = Request(record, prepared.Checklist.Select(i => i.Id), ValveStart).Approval! with { ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(20) };
            var result = await writes.SendWriteAsync(handle, record, ValveStart, approval);
            Assert.Null((await writes.GetWriteStatusAsync(result.RunId!)).End);
            Assert.True(_adapter.IsConnected);

            if (dies)
                await connection.DisposeAsync(); // the pipe just drops, no disconnect command
            else
                await adapter.DisconnectAsync();

            for (var i = 0; i < 200 && _adapter.IsConnected; i++)
                await Task.Delay(20);
            Assert.False(_adapter.IsConnected);
            Assert.Equal(ValveStop, _adapter.Sent[^1]);
            Assert.True(_adapter.ConnectedAtLastRequest); // stopped before the adapter was let go
            Assert.Contains("disconnected", File.ReadAllLines(AuditPath)[^1]);
            await adapter.DisposeAsync();
            await connection.DisposeAsync();
        }
        finally
        {
            cts.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    // ---------- approval ----------

    [Fact]
    public async Task Approval_WorksOnce()
    {
        var record = Install();
        var session = Session();
        var request = await ApprovedAsync(session, record);
        await session.SendAsync(_adapter, Channel(), request);
        _adapter.Sent.Clear();

        var ex = await Assert.ThrowsAsync<HostIpcException>(() => session.SendAsync(_adapter, Channel(), request));

        Assert.Equal(HostErrorCodes.ApprovalReused, ex.Code);
        Assert.Empty(_adapter.Sent);
    }

    [Fact]
    public async Task Approval_MissingExpiredTooLongOrForSomethingElse_IsRefused()
    {
        var record = Install();
        var session = Session();
        var good = await ApprovedAsync(session, record);
        var a = good.Approval!;
        var cases = new (SendWriteParams Request, string Code, string? Check)[]
        {
            (good with { Approval = null }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Approval),
            (good with { Approval = a with { TechnicianId = " " } }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Approval),
            (good with { Approval = a with { ExpiresUtc = _clock.Now } }, HostErrorCodes.ApprovalExpired, null),
            (good with { Approval = a with { ExpiresUtc = _clock.Now.AddSeconds(31) } }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Approval),
            (good with { Approval = a with { PayloadSha256 = Sha(new byte[] { 0x11, 0x02 }) } }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Approval),
            (good with { Approval = a with { Record = record with { RecordId = "r2" } } }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Approval),
            (good with { PayloadBase64 = Convert.ToBase64String(new byte[] { 0x11, 0x02 }) }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Payload),
            (good with { PayloadBase64 = "not base64!" }, HostErrorCodes.PolicyRefused, DeviceWriteChecks.Payload),
        };

        foreach (var (request, code, check) in cases)
        {
            var ex = await Assert.ThrowsAsync<HostIpcException>(() => session.SendAsync(_adapter, Channel(), request));
            Assert.Equal((code, check), (ex.Code, ex.Detail));
        }

        Assert.Empty(_adapter.Sent);
    }

    // ---------- vehicle state ----------

    [Fact]
    public async Task RunningEngineOrMovingVehicle_IsRefused()
    {
        var record = Install();
        foreach (var value in new[] { new PidValue { Name = "Engine RPM", Value = 700 }, new PidValue { Name = "Wheel-Based Vehicle Speed", Value = 3 } })
        {
            _adapter.Live = new[] { value };
            var ex = await Assert.ThrowsAsync<HostIpcException>(() => Session().PrepareAsync(_adapter, Channel(), record));
            Assert.Equal(HostErrorCodes.PreconditionFailed, ex.Code);
        }
    }

    [Fact]
    public async Task EngineStartedAfterTheChecklist_IsCaughtAtSend()
    {
        var record = Install();
        var session = Session();
        var request = await ApprovedAsync(session, record);
        _adapter.Live = new[] { new PidValue { Name = "Engine Speed", Value = 650 } };

        var ex = await Assert.ThrowsAsync<HostIpcException>(() => session.SendAsync(_adapter, Channel(), request));

        Assert.Equal(HostErrorCodes.PreconditionFailed, ex.Code);
        Assert.Empty(_adapter.Sent);
    }

    [Fact]
    public async Task SignalThatBecameUnreadable_WasNotConfirmed_SoNothingIsSent()
    {
        _adapter.Live = new[] { new PidValue { Name = "Engine Speed", Value = 0 }, new PidValue { Name = "Vehicle Speed", Value = 0 } };
        var record = Install();
        var session = Session();
        var prepared = await session.PrepareAsync(_adapter, Channel(), record);
        Assert.DoesNotContain(prepared.Checklist, i => i.Id is "engine_state" or "vehicle_stationary");
        Assert.Contains(prepared.Checklist, i => i.Id == "parking_brake");
        _adapter.Live = Array.Empty<PidValue>();

        var ex = await Assert.ThrowsAsync<HostIpcException>(() =>
            session.SendAsync(_adapter, Channel(), Request(record, prepared.Checklist.Select(i => i.Id))));

        Assert.Equal((HostErrorCodes.PreconditionFailed, "engine_state"), (ex.Code, ex.Detail));
        Assert.Empty(_adapter.Sent);
    }

    [Fact]
    public async Task RunningRequired_NeedsARunningEngine()
    {
        var record = Install(Record() with { EngineState = "running" });
        _adapter.Live = new[] { new PidValue { Name = "Engine Speed", Value = 0 } };
        await Assert.ThrowsAsync<HostIpcException>(() => Session().PrepareAsync(_adapter, Channel(), record));
        _adapter.Live = new[] { new PidValue { Name = "Engine Speed", Value = 700 } };
        Assert.NotNull(await Session().PrepareAsync(_adapter, Channel(), record));
    }

    // ---------- audit, transport, policy file ----------

    [Fact]
    public async Task AuditThatCannotBeWritten_StopsTheWrite()
    {
        var record = Install();
        Directory.CreateDirectory(AuditPath); // a folder where the file should be
        var session = Session();

        var request = await ApprovedAsync(session, record);
        var ex = await Assert.ThrowsAsync<HostIpcException>(() => session.SendAsync(_adapter, Channel(), request));

        Assert.Equal(DeviceWriteChecks.Audit, ex.Detail);
        Assert.Empty(_adapter.Sent);
    }

    [Theory]
    [InlineData("1101", true)]
    [InlineData("3E00", true)]
    [InlineData("1003", true)]
    [InlineData("1002", false)]
    [InlineData("1100", false)]
    [InlineData("1181", false)]
    [InlineData("110100", false)]
    [InlineData("14FFFFFF", false)]
    [InlineData("2E123400", false)]
    [InlineData("2F12340301", true)]
    [InlineData("2F123400", true)]
    [InlineData("2F123404", false)]
    [InlineData("2F1234", false)]
    [InlineData("31010203", true)]
    [InlineData("31020203", true)]
    [InlineData("31030203", false)]
    [InlineData("310102", false)]
    [InlineData("2701", false)]
    [InlineData("340000", false)]
    [InlineData("", false)]
    public void TransportAllowList_HoldsOnlyTheEnabledServices(string hex, bool allowed) =>
        Assert.Equal(allowed, WriteServiceAllowList.IsAllowed(Convert.FromHexString(hex)));

    [Fact]
    public void PolicyFile_ANormalUserCanChange_IsIgnored()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "device-writes.json");
        Assert.Null(DeviceWritePolicyFile.Load(path).Policy);

        File.WriteAllText(path, """{"format_version":1,"packages":[]}""");

        Assert.Contains("administrator", DeviceWritePolicyFile.Load(path).Problem);
        Assert.NotNull(DeviceWritePolicyFile.Load(path, _ => null).Policy);
        File.WriteAllText(path, """{"format_version":2,"packages":[]}""");
        Assert.Null(DeviceWritePolicyFile.Load(path, _ => null).Policy);
        File.WriteAllText(path, "{");
        Assert.Null(DeviceWritePolicyFile.Load(path, _ => null).Policy);
    }

    [Theory]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)", true)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;FRFW;;;BU)", false)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;WD;;;AU)", false)]
    [InlineData("O:BAD:P(A;;FA;;;BA)(A;;GW;;;WD)", false)]
    [InlineData("O:BUD:P(A;;FA;;;BA)(A;;FR;;;BU)", false)]
    [InlineData("O:BAD:NO_ACCESS_CONTROL", false)]
    public void PolicyFile_IsTrusted_OnlyWhenAdministratorsAloneCanChangeIt(string sddl, bool trusted)
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        Assert.Equal(trusted, DeviceWritePolicyFile.ProtectionProblem(security) is null);
    }

    [Fact]
    public void PolicyHelper_ParsesItsArguments_AndRefusesOddOnes()
    {
        var sha = new string('a', 64);
        var allow = new[] { "--allow-writes", "--package", "test-pkg", "--version", "1.0.0", "--sha256", sha, "--capability", "reset_services" };
        var (package, entry, error) = WritePolicyArguments.Parse(allow);
        Assert.Null(error);
        Assert.Equal("test-pkg", package);
        Assert.Equal(sha, entry!.ManifestSha256);
        Assert.Null(WritePolicyArguments.Parse(new[] { "--revoke-writes", "--package", "test-pkg" }).Error);
        var both = WritePolicyArguments.Parse(WritePolicyArguments.Allow(
            new OemRecordRef { PackageId = "test-pkg", Version = "1.0.0", ManifestSha256 = sha }, new[] { "reset_services", "actuator_test" }));
        Assert.Equal(new[] { "reset_services", "actuator_test" }, both.Entry!.Capabilities);
        Assert.NotNull(WritePolicyArguments.Parse(allow.Select(a => a == "reset_services" ? "reset_services,ecu_coding" : a).ToArray()).Error);

        Assert.NotNull(WritePolicyArguments.Parse(allow.Select(a => a == "reset_services" ? "ecu_coding" : a).ToArray()).Error);
        Assert.NotNull(WritePolicyArguments.Parse(allow.Select(a => a == "test-pkg" ? "..\\x" : a).ToArray()).Error);
        Assert.NotNull(WritePolicyArguments.Parse(allow.Select(a => a == sha ? "abc" : a).ToArray()).Error);
        Assert.NotNull(WritePolicyArguments.Parse(allow.Append("--revoke-writes").ToArray()).Error);
    }

    [Fact]
    public void PolicyEdit_ReplacesOnePackage_AndKeepsTheOthers()
    {
        var a = new DeviceWritePolicyEntry { PackageId = "a", Version = "1.0.0" };
        var policy = DeviceWritePolicyFile.Edit(DeviceWritePolicyFile.Edit(null, "a", a), "b", a with { PackageId = "b" });
        policy = DeviceWritePolicyFile.Edit(policy, "a", a with { Version = "2.0.0" });
        Assert.Equal(new[] { "b", "a" }, policy.Packages.Select(p => p.PackageId));
        Assert.Equal("2.0.0", policy.Packages[1].Version);
        Assert.Equal("b", Assert.Single(DeviceWritePolicyFile.Edit(policy, "a", null).Packages).PackageId);
    }

    // ---------- over the pipe ----------

    [Fact]
    public async Task Reset_CrossesTheHostPipe_WhileSendRequestStaysReadOnly()
    {
        var record = Install();
        var (pipe, token) = HostProcess.GenerateSessionIdentity();
        using var cts = new CancellationTokenSource();
        var server = new HostServer(pipe, token, new Provider(_adapter), Options() with { Time = TimeProvider.System }).RunAsync(cts.Token);
        try
        {
            await using var connection = await HostConnection.ConnectAsync(pipe, token);
            await using var adapter = new HostDiagnosticAdapter(connection, Provider.Device, ProtocolType.UDS);
            await adapter.ConnectAsync();
            var raw = (IRawDiagnosticChannel)adapter;
            var writes = (IDeviceWriteClient)adapter;
            var handle = await raw.OpenChannelAsync(Channel());

            var blocked = await raw.SendRequestAsync(handle, Reset, 1000);
            Assert.True(blocked.IsNegative);
            Assert.Empty(_adapter.Sent);

            var prepared = await writes.PrepareWriteAsync(handle, record);
            var approval = Request(record, prepared.Checklist.Select(i => i.Id)).Approval!;
            approval = approval with { ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(20) };
            var result = await writes.SendWriteAsync(handle, record, Reset, approval);
            Assert.Equal(WriteOutcomes.Accepted, result.Outcome);

            var again = await Assert.ThrowsAsync<HostIpcException>(() => writes.SendWriteAsync(handle, record, Reset, approval));
            Assert.Equal(HostErrorCodes.ApprovalReused, again.Code);
            _policy = new DeviceWritePolicyState(null, "off");
            var off = await Assert.ThrowsAsync<HostIpcException>(() => writes.PrepareWriteAsync(handle, record));
            Assert.Equal((HostErrorCodes.PolicyRefused, DeviceWriteChecks.AdminPolicy), (off.Code, off.Detail));
            Assert.Single(_adapter.Sent, s => s == "1101");
        }
        finally
        {
            cts.Cancel();
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    // ---------- fakes ----------

    private static RawDiagnosticResponse Nrc(byte service, byte nrc) => new()
    {
        IsNegative = true, Negative = new DiagnosticNegativeResponse { ServiceId = service, Nrc = nrc, Name = "nrc" },
    };

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Provider(FakeEcuAdapter adapter) : IHostDeviceProvider
    {
        public static readonly DeviceInfo Device = new()
        {
            Id = "j2534:fake", Name = "Fake J2534", Kind = "j2534", Protocols = new[] { ProtocolType.UDS },
        };

        public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DeviceInfo>>(new[] { Device });

        public Task<IDiagnosticAdapter> ConnectAsync(string deviceId, ProtocolType? protocol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IDiagnosticAdapter>(adapter);
    }

    /// <summary>Real-hardware-style adapter whose ECU answers positively unless <see cref="Answer"/> says otherwise.</summary>
    private sealed class FakeEcuAdapter : IDiagnosticAdapter, IVehicleWriteTransportSource, IVehicleWriteTransport,
        IRawChannelSource, IRawDiagnosticChannel
    {
        public List<string> Sent { get; } = new();
        public Func<byte[], RawDiagnosticResponse> Answer { get; set; } =
            p => new RawDiagnosticResponse { Data = p.Select((b, i) => i == 0 ? (byte)(b + 0x40) : b).ToArray() };
        public bool ConnectedAtLastRequest { get; private set; }
        public IReadOnlyList<PidValue> Live { get; set; } = Array.Empty<PidValue>();

        public string Name => "Fake";
        public bool IsConnected { get; private set; }
        public bool IsSimulated => false;
        public IReadOnlyList<ProtocolType> SupportedProtocols => new[] { ProtocolType.UDS };
#pragma warning disable CS0067
        public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067

        public IVehicleWriteTransport OpenWriteTransport(DiagnosticChannelAddressing addressing) => this;

        Task<RawDiagnosticResponse> IVehicleWriteTransport.RequestAsync(byte[] payload, int timeoutMs, CancellationToken cancellationToken)
        {
            WriteServiceAllowList.Require(payload);
            Sent.Add(Convert.ToHexString(payload));
            ConnectedAtLastRequest = IsConnected;
            return Task.FromResult(Answer(payload));
        }

        public Task<IRawDiagnosticChannel> OpenRawChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default) =>
            Task.FromResult<IRawDiagnosticChannel>(this);

        public Task<DiagnosticChannelHandle> OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiagnosticChannelHandle { ChannelId = "c1", Protocol = ProtocolType.UDS });

        public Task<RawDiagnosticResponse> SendRequestAsync(DiagnosticChannelHandle channel, byte[] requestPayload, int timeoutMs = 3000, CancellationToken cancellationToken = default)
        {
            Sent.Add("raw " + Convert.ToHexString(requestPayload));
            return Task.FromResult(new RawDiagnosticResponse());
        }

        public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ConnectAsync(CancellationToken cancellationToken = default) { IsConnected = true; return Task.CompletedTask; }
        public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
        public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new VehicleInfo { Vin = "1FTRX12W74NC11408", Protocol = ProtocolType.UDS });
        public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) =>
            Task.FromResult(Live);
        public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DtcReadout>>(Array.Empty<DtcReadout>());
        public Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) => Task.FromResult<FreezeFrameData?>(null);
    }
}
