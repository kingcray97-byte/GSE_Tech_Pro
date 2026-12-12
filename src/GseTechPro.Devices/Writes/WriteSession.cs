using System.Globalization;
using System.Security.Cryptography;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices.Writes;

/// <summary>Where the host takes its own gate inputs from, and its time limits. Defaults are the installed locations.</summary>
public sealed record WriteSessionOptions
{
    public Func<DeviceWritePolicyState> LoadPolicy { get; init; } = () => DeviceWritePolicyFile.Load();
    public Func<OemRecordRef, InstalledRecord> ReadRecord { get; init; } = record => new InstalledRecordReader().Read(record);
    public DeviceWriteAudit Audit { get; init; } = new();
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long one request may take, including "response pending" answers.</summary>
    public int RequestTimeoutMs { get; init; } = 5000;

    /// <summary>How long to wait for the ECU to answer again after a reset.</summary>
    public TimeSpan RecoveryTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RecoveryPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>TesterPresent interval while a function runs. ECUs drop a non-default session after about 5 s of silence.</summary>
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Time allowed for each attempt at a stop request.</summary>
    public int StopTimeoutMs { get; init; } = 2000;
}

/// <summary>
/// The only component that sends state-changing OEM requests to a real vehicle (ADR-017). It trusts nothing the
/// caller says about the gates: the administrator policy, the package record, the payload, the channel and the
/// vehicle state are read or built here, for every single write. One instance per pipe connection.
/// </summary>
public sealed class WriteSession
{
    private const string EngineItem = "engine_state";
    private const string StationaryItem = "vehicle_stationary";

    private static readonly string[] EngineSpeedNames = { "Engine Speed", "Engine RPM" };
    private static readonly string[] VehicleSpeedNames = { "Wheel-Based Vehicle Speed", "Vehicle Speed" };

    private readonly WriteSessionOptions _options;
    private readonly HashSet<string> _usedNonces = new(StringComparer.Ordinal);
    private string? _vin;
    private WriteRun? _run;

    public WriteSession(WriteSessionOptions? options = null) => _options = options ?? new WriteSessionOptions();

    /// <summary>Runs every check that needs no approval and returns what the technician must see. Changes nothing on the vehicle.</summary>
    public async Task<PrepareWriteResult> PrepareAsync(
        IDiagnosticAdapter adapter, DiagnosticChannelAddressing channel, OemRecordRef record, CancellationToken ct = default)
    {
        RequireNothingRunning();
        _vin = null; // never carry a VIN over from an earlier vehicle
        var checkedRecord = CheckRecord(record, channel);
        var transport = OpenTransport(adapter, channel);
        var state = await ReadStateAsync(adapter, checkedRecord, ct).ConfigureAwait(false);

        try { _vin = (await adapter.GetVehicleInfoAsync(ct).ConfigureAwait(false)).Vin; }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* unknown VIN stays null */ }

        return new PrepareWriteResult
        {
            RecordName = checkedRecord.Installed.Name,
            PayloadBase64 = Convert.ToBase64String(checkedRecord.Plan.Payload),
            Warnings = checkedRecord.Warnings,
            Checklist = state.Checklist,
            Readings = state.Readings,
            MaxDurationSeconds = checkedRecord.Plan.MaxDurationSeconds,
            Vin = _vin,
            IsSimulated = transport.IsSimulated,
        };
    }

    /// <summary>Re-runs every check, uses up the approval, and sends the one request.</summary>
    /// <exception cref="HostIpcException">A check failed; nothing that changes state was sent.</exception>
    public async Task<SendWriteResult> SendAsync(
        IDiagnosticAdapter adapter, DiagnosticChannelAddressing channel, SendWriteParams request, CancellationToken ct = default)
    {
        var line = new DeviceWriteAuditLine
        {
            AuditId = Guid.NewGuid().ToString("N"),
            WindowsUser = $"{Environment.UserDomainName}\\{Environment.UserName}",
            TechnicianId = request.Approval?.TechnicianId,
            Vin = _vin,
            Record = request.Record,
            RequestId = Hex(channel.RequestId),
            ResponseId = Hex(channel.ResponseId),
            Payload = request.PayloadBase64,
            Acknowledged = request.Approval?.PreconditionsAcknowledged,
            IsSimulated = adapter.IsSimulated,
        };

        CheckedRecord record;
        IVehicleWriteTransport transport;
        try
        {
            RequireNothingRunning();
            record = CheckRecord(request.Record, channel);
            line = line with { EcuId = record.Ecu.Id };
            CheckPayload(request, record.Plan.Payload);
            line = line with { Payload = Convert.ToHexString(record.Plan.Payload) };
            UseApproval(request, record.Plan.Payload);
            transport = OpenTransport(adapter, channel);

            var state = await ReadStateAsync(adapter, record, ct).ConfigureAwait(false);
            line = line with { Readings = state.Readings };
            var ticked = request.Approval!.PreconditionsAcknowledged.ToHashSet(StringComparer.Ordinal);
            if (state.Checklist.FirstOrDefault(i => !ticked.Contains(i.Id)) is { } missing)
                throw new HostIpcException(HostErrorCodes.PreconditionFailed, $"Not confirmed: {missing.Text}", missing.Id);
        }
        catch (Exception ex)
        {
            TryAudit(line with { Event = "refused", Detail = ex.Message });
            throw;
        }

        // On disk before anything goes out. No audit record, no write (ADR-017 §7).
        try
        {
            _options.Audit.Append(line with { Event = "sending", TimeUtc = _options.Time.GetUtcNow() });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refuse(DeviceWriteChecks.Audit, $"The audit record could not be written, so nothing was sent: {ex.Message}");
        }

        SendWriteResult result;
        try
        {
            result = record.Plan.Stop is null
                ? await ExecuteAsync(transport, record.Plan, ct).ConfigureAwait(false)
                : await StartRunAsync(transport, record.Plan, line, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryAudit(line with { Event = "result", Outcome = "error", Detail = ex.Message });
            throw;
        }

        result = result with { AuditId = line.AuditId, IsSimulated = transport.IsSimulated };
        TryAudit(line with
        {
            Event = "result",
            Outcome = result.Outcome,
            Response = ResponseText(result.DataBase64, result.Negative),
            EcuAnsweredAfterwards = result.EcuAnsweredAfterwards,
        });
        return result;
    }

    /// <summary>State of a started function, and how it ended once it has.</summary>
    public WriteRunStatus GetStatus(string runId) => RequireRun(runId).Status;

    /// <summary>Ends a started function now. Asking again returns how it ended.</summary>
    public async Task<WriteRunStatus> StopAsync(string runId) =>
        new() { End = await RequireRun(runId).EndAsync(WriteEndReasons.Technician).ConfigureAwait(false) };

    /// <summary>Ends whatever is running because the app or the connection goes away. Call it before the adapter closes.</summary>
    public async Task EndAllAsync()
    {
        if (_run is { } run)
            await run.EndAsync(WriteEndReasons.Disconnected).ConfigureAwait(false);
        _run = null;
    }

    private WriteRun RequireRun(string runId) => _run is { } run && string.Equals(run.Id, runId, StringComparison.Ordinal)
        ? run
        : throw new HostIpcException(HostErrorCodes.InvalidRequest, "That test is not known to the device program. Check the module.");

    private void RequireNothingRunning()
    {
        if (_run is { IsRunning: true })
            throw new HostIpcException(HostErrorCodes.PreconditionFailed, "Another test is still running. Stop it first.");
    }

    /// <summary>Starts a function that has to be ended again, and puts the watchdog on it.</summary>
    private async Task<SendWriteResult> StartRunAsync(
        IVehicleWriteTransport transport, DeviceWritePlan plan, DeviceWriteAuditLine line, CancellationToken ct)
    {
        if (await EnterSessionAsync(transport, plan, ct).ConfigureAwait(false) is { } refused)
            return refused;

        void Ended(WriteRunEnd end) => TryAudit(line with
        {
            Event = "ended",
            Payload = Convert.ToHexString(plan.Stop!),
            Outcome = end.Outcome,
            Response = ResponseText(end.DataBase64, end.Negative),
            Detail = end.Reason,
        });

        var started = _options.Time.GetTimestamp();
        SendWriteResult? result = null;
        try
        {
            result = await SendOnceAsync(transport, plan.Payload, ct).ConfigureAwait(false);
        }
        finally
        {
            // No valid answer, or an error on the way: the function may be running, so end it.
            if (result is null or { Outcome: WriteOutcomes.NoAnswer })
            {
                var end = await WriteRun.StopAsync(transport, plan.Stop!, WriteEndReasons.StartUncertain, _options).ConfigureAwait(false);
                Ended(end);
                if (result is not null)
                    result = result with { End = end };
            }
        }

        if (result.Outcome != WriteOutcomes.Accepted)
            return result;
        _run = new WriteRun(line.AuditId, transport, plan.Stop!, plan.MaxDurationSeconds!.Value, started, _options, Ended);
        return result with { RunId = _run.Id };
    }

    /// <summary>Enters the record's diagnostic session; returns the module's refusal, or null to go on.</summary>
    private async Task<SendWriteResult?> EnterSessionAsync(IVehicleWriteTransport transport, DeviceWritePlan plan, CancellationToken ct)
    {
        if (plan.Session is { } session)
        {
            RawDiagnosticResponse answer;
            try
            {
                answer = await transport.RequestAsync(
                    new[] { UdsServices.DiagnosticSessionControl, session }, _options.RequestTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new HostIpcException(HostErrorCodes.PreconditionFailed, "The module did not answer the session request. Nothing else was sent.", DeviceWriteChecks.Session);
            }

            if (answer.IsNegative)
                return new SendWriteResult { Outcome = WriteOutcomes.Refused, Negative = answer.Negative };
            if (answer.Data is not [0x50, var entered, ..] || entered != session)
                throw new HostIpcException(HostErrorCodes.PreconditionFailed, "The module gave an unexpected answer to the session request. Nothing else was sent.", DeviceWriteChecks.Session);
        }

        return null;
    }

    /// <summary>Sends the request once. A refusal or silence is reported as it is, never retried.</summary>
    private async Task<SendWriteResult> SendOnceAsync(IVehicleWriteTransport transport, byte[] payload, CancellationToken ct)
    {
        try
        {
            var answer = await transport.RequestAsync(payload, _options.RequestTimeoutMs, ct).ConfigureAwait(false);
            // "Response pending" that never resolved: the ECU took the request and gave no final answer.
            if (answer.Negative is { Nrc: UdsNrc.RequestCorrectlyReceivedResponsePending })
                return new SendWriteResult { Outcome = WriteOutcomes.NoAnswer, Negative = answer.Negative };
            if (answer.IsNegative)
                return new SendWriteResult { Outcome = WriteOutcomes.Refused, Negative = answer.Negative };
            return new SendWriteResult
            {
                Outcome = IsPositiveAnswer(payload, answer.Data) ? WriteOutcomes.Accepted : WriteOutcomes.NoAnswer,
                DataBase64 = Convert.ToBase64String(answer.Data),
            };
        }
        catch (TimeoutException)
        {
            return new SendWriteResult { Outcome = WriteOutcomes.NoAnswer };
        }
    }

    /// <summary>True when the answer is for exactly this request: service + $40, then the echoed identifier.</summary>
    internal static bool IsPositiveAnswer(byte[] request, byte[] answer)
    {
        // $11 echoes the reset type, $2F the DID, $31 the sub-function and the routine id (ISO 14229-1).
        var echoed = request[0] switch
        {
            UdsServices.InputOutputControlByIdentifier => 2,
            UdsServices.RoutineControl => 3,
            _ => 1,
        };
        return answer.Length > echoed && answer[0] == request[0] + 0x40 &&
            answer.AsSpan(1, echoed).SequenceEqual(request.AsSpan(1, echoed));
    }

    /// <summary>Sends a request with nothing to end afterwards, then waits for the ECU to answer again.</summary>
    private async Task<SendWriteResult> ExecuteAsync(IVehicleWriteTransport transport, DeviceWritePlan plan, CancellationToken ct)
    {
        if (await EnterSessionAsync(transport, plan, ct).ConfigureAwait(false) is { } refused)
            return refused;
        var result = await SendOnceAsync(transport, plan.Payload, ct).ConfigureAwait(false);
        if (result.Outcome == WriteOutcomes.Refused)
            return result;
        return result with { EcuAnsweredAfterwards = await WaitForEcuAsync(transport, ct).ConfigureAwait(false) };
    }

    /// <summary>Polls with TesterPresent (read-only) until the ECU answers again or the time is up.</summary>
    private async Task<bool> WaitForEcuAsync(IVehicleWriteTransport transport, CancellationToken ct)
    {
        var start = _options.Time.GetTimestamp();
        do
        {
            await Task.Delay(_options.RecoveryPollInterval, ct).ConfigureAwait(false);
            try
            {
                var answer = await transport.RequestAsync(new byte[] { UdsServices.TesterPresent, 0x00 }, 1000, ct).ConfigureAwait(false);
                if (answer.IsNegative || answer.Data is [0x7E, ..])
                    return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Expected while the ECU restarts.
            }
        }
        while (_options.Time.GetElapsedTime(start) < _options.RecoveryTimeout);

        return false;
    }

    // ---------- checks ----------

    private CheckedRecord CheckRecord(OemRecordRef record, DiagnosticChannelAddressing channel)
    {
        var policy = _options.LoadPolicy();
        if (policy.Policy is null)
            throw Refuse(DeviceWriteChecks.AdminPolicy, policy.Problem);
        if (DeviceWriteRules.CapabilityOf(record.Section) is not { } capability || !policy.Policy.Allows(record, capability))
            throw Refuse(DeviceWriteChecks.AdminPolicy, DeviceWritePolicyFile.NotAllowedReason);

        var installed = _options.ReadRecord(record);
        var plan = installed.Plan();
        if (!plan.Allowed)
            throw Refuse(plan.FailedCheck!, plan.Reason);

        var warnings = SafetyWarningTexts.Resolve(installed.SafetyWarningRefs);
        if (warnings.Count == 0)
            throw Refuse(DeviceWriteChecks.SafetyWarning, "None of the package's safety warnings for this is known to the app.");
        if (!DeviceWriteRules.ChannelMatches(channel, installed.Ecu!))
            throw Refuse(DeviceWriteChecks.Channel, "The open channel does not talk to the module this function is for.");

        return new CheckedRecord(installed, installed.Ecu!, plan, warnings);
    }

    private static void CheckPayload(SendWriteParams request, byte[] expected)
    {
        byte[] payload;
        try { payload = Convert.FromBase64String(request.PayloadBase64 ?? ""); }
        catch (FormatException) { payload = Array.Empty<byte>(); }
        if (!payload.AsSpan().SequenceEqual(expected))
            throw Refuse(DeviceWriteChecks.Payload, "The request does not match the package record.");
    }

    private void UseApproval(SendWriteParams request, byte[] payload)
    {
        if (request.Approval is not { } approval || string.IsNullOrWhiteSpace(approval.Nonce) ||
            string.IsNullOrWhiteSpace(approval.TechnicianId) || approval.PreconditionsAcknowledged is null)
            throw Refuse(DeviceWriteChecks.Approval, "The technician has not approved this write.");
        if (approval.Record != request.Record ||
            !string.Equals(approval.PayloadSha256, Convert.ToHexString(SHA256.HashData(payload)), StringComparison.OrdinalIgnoreCase))
            throw Refuse(DeviceWriteChecks.Approval, "The approval is for a different write.");

        var now = _options.Time.GetUtcNow();
        if (approval.ExpiresUtc <= now)
            throw new HostIpcException(HostErrorCodes.ApprovalExpired, "The approval has expired. Nothing was sent; start again.");
        if (approval.ExpiresUtc > now.AddSeconds(WriteApproval.MaxValiditySeconds))
            throw Refuse(DeviceWriteChecks.Approval, "The approval is valid for too long.");
        if (!_usedNonces.Add(approval.Nonce))
            throw new HostIpcException(HostErrorCodes.ApprovalReused, "The approval was already used. Nothing was sent; start again.");
    }

    private static IVehicleWriteTransport OpenTransport(IDiagnosticAdapter adapter, DiagnosticChannelAddressing channel) =>
        adapter is IVehicleWriteTransportSource source
            ? source.OpenWriteTransport(channel)
            : throw new HostIpcException(HostErrorCodes.Unsupported, "This vehicle interface cannot run resets or tests. Use a J2534 interface.");

    // ---------- vehicle state (ADR-017 §3) ----------

    private static async Task<VehicleState> ReadStateAsync(IDiagnosticAdapter adapter, CheckedRecord record, CancellationToken ct)
    {
        IReadOnlyList<PidValue> live;
        try
        {
            live = await adapter.ReadLiveDataAsync(EngineSpeedNames.Concat(VehicleSpeedNames).ToArray(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            live = Array.Empty<PidValue>(); // not readable: the technician confirms instead
        }

        var engine = Find(live, EngineSpeedNames);
        var speed = Find(live, VehicleSpeedNames);
        var checklist = new List<WriteChecklistItem>();
        void Ask(string id, string text) => checklist.Add(new WriteChecklistItem { Id = id, Text = text });

        // More than one module can report a speed; every report has to agree.
        if (record.Plan.EngineState == OemEngineStates.Off)
        {
            if (engine.Any(v => v.Value != 0))
                throw new HostIpcException(HostErrorCodes.PreconditionFailed, $"The engine is running ({Show(engine)}). Turn it off and try again.", EngineItem);
            if (engine.Count == 0)
                Ask(EngineItem, "The engine is off (the app cannot read engine speed on this connection).");
        }
        else if (record.Plan.EngineState == OemEngineStates.Running)
        {
            if (engine.Any(v => v.Value <= 0))
                throw new HostIpcException(HostErrorCodes.PreconditionFailed, "The engine is not running, and this function needs it running.", EngineItem);
            if (engine.Count == 0)
                Ask(EngineItem, "The engine is running (the app cannot read engine speed on this connection).");
        }

        if (speed.Any(v => v.Value != 0))
            throw new HostIpcException(HostErrorCodes.PreconditionFailed, $"The vehicle is moving ({Show(speed)}).", StationaryItem);
        if (speed.Count == 0)
            Ask(StationaryItem, "The vehicle is standing still (the app cannot read vehicle speed on this connection).");

        Ask("parking_brake", "The parking brake is applied and the wheels are chocked.");
        Ask("battery_support", "A battery charger or support unit is connected, so the voltage stays steady.");
        Ask("stored_energy", "Lockout/tagout is in place where the procedure requires it, stored hydraulic and air pressure is released, and high voltage is isolated.");
        Ask("aircraft_clear", "The equipment is not coupled to an aircraft or close to one.");
        if (record.Installed.Actuator is not null)
            Ask("clear_of_parts", "Everyone is clear of the parts this test can move, and someone watches the equipment until it ends.");
        for (var i = 0; i < record.Installed.Preconditions.Count; i++)
            Ask(string.Create(CultureInfo.InvariantCulture, $"package_{i + 1}"), record.Installed.Preconditions[i]);

        return new VehicleState(checklist, engine.Concat(speed).ToList());
    }

    private static List<PidValue> Find(IReadOnlyList<PidValue> live, string[] names) =>
        live.Where(v => names.Contains(v.Name, StringComparer.OrdinalIgnoreCase) && double.IsFinite(v.Value)).ToList();

    private static string Show(List<PidValue> values) =>
        string.Join(", ", values.Select(v => string.Create(CultureInfo.InvariantCulture, $"{v.Name} {v.Value:0.#} {v.Unit}")));

    private static string? ResponseText(string? dataBase64, DiagnosticNegativeResponse? negative) =>
        dataBase64 is not null ? Convert.ToHexString(Convert.FromBase64String(dataBase64))
        : negative is not null ? $"7F{negative.ServiceId:X2}{negative.Nrc:X2}" : null;

    private static string? Hex(uint? id) => id is { } v ? $"0x{v:X}" : null;

    private void TryAudit(DeviceWriteAuditLine line)
    {
        try { _options.Audit.Append(line with { TimeUtc = _options.Time.GetUtcNow() }); }
        catch (Exception ex) { Console.WriteLine($"[Host32] Audit record not written: {ex.Message}"); }
    }

    private static HostIpcException Refuse(string check, string message) => new(HostErrorCodes.PolicyRefused, message, check);

    private sealed record CheckedRecord(InstalledRecord Installed, OemEcu Ecu, DeviceWritePlan Plan, IReadOnlyList<string> Warnings);
    private sealed record VehicleState(IReadOnlyList<WriteChecklistItem> Checklist, IReadOnlyList<PidValue> Readings);
}
