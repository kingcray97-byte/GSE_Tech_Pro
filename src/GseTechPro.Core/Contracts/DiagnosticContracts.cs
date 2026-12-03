using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;

namespace GseTechPro.Core.Contracts;

/// <summary>A DTC as read from the bus/adapter (not yet persisted).</summary>
public sealed record DtcReadout
{
    public string Code { get; init; } = "";
    public ProtocolType Protocol { get; init; }
    public int? Spn { get; init; }
    public int? Fmi { get; init; }
    public DtcStatus Status { get; init; } = DtcStatus.Active;
    public string? Description { get; init; }
    public string? Severity { get; init; }
    /// <summary>
    /// Data provenance: <c>true</c> when this code came from the simulator rather than real
    /// hardware. Defaults to <c>false</c> (real) so real adapters need not set it; the simulator
    /// must explicitly opt in. Carried over the IPC boundary so the app can badge/refuse simulated
    /// data even when it did not construct the adapter itself.
    /// </summary>
    public bool IsSimulated { get; init; }
}

/// <summary>A single live-data parameter (PID) value as reported by the adapter.</summary>
public sealed record PidValue
{
    public string Name { get; init; } = "";
    public double Value { get; init; }
    /// <summary>
    /// Unit as reported by the adapter (e.g. "kPa", "V", "°C"). Adapters MAY report display units,
    /// so consumers MUST canonicalize before display: <c>UnitConverter.ToCanonical(Value, Unit)</c>
    /// guarded by <c>UnitConverter.IsKnownUnit(Unit)</c> (skip/raw display when unknown).
    /// </summary>
    public string Unit { get; init; } = "";
    /// <summary>ISO-8601 UTC.</summary>
    public string Timestamp { get; init; } = Clock.UtcNow;
    /// <summary>
    /// Data provenance: <c>true</c> when this reading came from the simulator rather than real
    /// hardware. Defaults to <c>false</c> (real) so real adapters need not set it; the simulator
    /// must explicitly opt in. Crosses the IPC boundary with the value so a recording of simulated
    /// data stays marked simulated even when replayed later.
    /// </summary>
    public bool IsSimulated { get; init; }
}

/// <summary>
/// One OBD-II readiness monitor as the ECU reported it (SAE J1979 / ISO 15031-5, service $01 PID $01).
/// Only monitors the ECU says it supports are reported; nothing is assumed for the others.
/// </summary>
public sealed record ReadinessMonitorStatus
{
    /// <summary>Who answered (e.g. "ECM (7E8)").</summary>
    public string Ecu { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>True for the continuous monitors (misfire, fuel system, comprehensive component).</summary>
    public bool IsContinuous { get; init; }
    /// <summary>True when the ECU reports the monitor's test as complete since codes were last cleared.</summary>
    public bool IsComplete { get; init; }
}

/// <summary>
/// The OBD-II readiness status read from the vehicle (service $01 PID $01), per ECU that answered.
/// </summary>
public sealed record ReadinessReport
{
    /// <summary>ISO-8601 UTC.</summary>
    public string ReadAt { get; init; } = Clock.UtcNow;
    public IReadOnlyList<ReadinessMonitorStatus> Monitors { get; init; } = Array.Empty<ReadinessMonitorStatus>();
    /// <summary>True when any answering ECU reports the MIL commanded on.</summary>
    public bool MilOn { get; init; }
    /// <summary>Sum of the emission-related DTC counts the ECUs report in PID $01.</summary>
    public int DtcCount { get; init; }
    /// <summary>True when this report came from the simulator rather than real hardware.</summary>
    public bool IsSimulated { get; init; }
}

/// <summary>
/// One OBD-II on-board monitor test result (SAE J1979 / ISO 15031-5, service $06), as the ECU
/// reported it. Pass/fail comes only from the limits the ECU sent, never from limits we set.
/// </summary>
public sealed record MonitorTestResult
{
    /// <summary>Who answered (e.g. "ECU 7E8").</summary>
    public string Ecu { get; init; } = "";

    /// <summary>CAN: the OBD monitor ID (OBDMID). Legacy (non-CAN): null.</summary>
    public byte? MonitorId { get; init; }

    /// <summary>Monitor name for the OBDMID, or "Manufacturer specific" when not a standard ID.</summary>
    public string MonitorName { get; init; } = "";

    /// <summary>Test ID (CAN: standardized $01–$7F or manufacturer $80–$FE; legacy: the requested TID).</summary>
    public byte TestId { get; init; }

    /// <summary>Legacy (non-CAN) component ID, without its min/max flag bit. Null on CAN.</summary>
    public byte? ComponentId { get; init; }

    public string TestName { get; init; } = "";

    /// <summary>The test value: scaled when <see cref="IsScaled"/>, else the raw number.</summary>
    public double Value { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }

    /// <summary>Unit text; empty for a raw, unscaled value.</summary>
    public string Unit { get; init; } = "";

    /// <summary>True when the value was converted with a J1979 unit and scaling ID. False = raw counts.</summary>
    public bool IsScaled { get; init; }

    /// <summary>CAN unit and scaling ID, when present.</summary>
    public byte? UnitAndScalingId { get; init; }

    /// <summary>True when the value is within the ECU's limits, false when outside.</summary>
    public bool Passed { get; init; }
}

/// <summary>The service $06 results read from the vehicle. Empty <see cref="Results"/> = nothing reported.</summary>
public sealed record MonitorTestReport
{
    /// <summary>ISO-8601 UTC.</summary>
    public string ReadAt { get; init; } = Clock.UtcNow;
    public IReadOnlyList<MonitorTestResult> Results { get; init; } = Array.Empty<MonitorTestResult>();
    /// <summary>True when the vehicle answered on CAN (OBDMID format), false for the legacy TID/CID format.</summary>
    public bool IsCan { get; init; }
    public bool IsSimulated { get; init; }
}

/// <summary>
/// OBD-II service $08 test IDs (SAE J1979 / ISO 15031-5, "request control of on-board system,
/// test or component"). Only the IDs the app can run are named here.
/// </summary>
public static class ObdOnBoardTestIds
{
    /// <summary>TID $00: which TIDs $01–$20 the ECU supports (bit-encoded reply).</summary>
    public const byte SupportedTests = 0x00;

    /// <summary>TID $01: evaporative system leak test (the ECU seals the EVAP system for an off-board leak test).</summary>
    public const byte EvapLeakTest = 0x01;

    /// <summary>Display name for a TID; unnamed TIDs are shown by number only.</summary>
    public static string Name(byte testId) => testId switch
    {
        EvapLeakTest => "EVAP system leak test",
        _ => $"Test ID ${testId:X2}",
    };
}

/// <summary>The service $08 test IDs one ECU reported as supported (TID $00 reply).</summary>
public sealed record OnBoardTestSupport
{
    /// <summary>Who answered (e.g. "ECU 7E8").</summary>
    public string Ecu { get; init; } = "";
    public IReadOnlyList<byte> TestIds { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// The service $08 support read from the vehicle (TID $00), per ECU that answered. An empty
/// <see cref="Ecus"/> means no ECU answered: the vehicle does not offer on-board tests.
/// </summary>
public sealed record OnBoardTestSupportReport
{
    /// <summary>ISO-8601 UTC.</summary>
    public string ReadAt { get; init; } = Clock.UtcNow;
    public IReadOnlyList<OnBoardTestSupport> Ecus { get; init; } = Array.Empty<OnBoardTestSupport>();
    public bool IsSimulated { get; init; }
}

/// <summary>A request to run a service $08 on-board test. Refused unless <see cref="Confirmed"/>.</summary>
public sealed record OnBoardTestParams
{
    public byte TestId { get; init; }

    /// <summary>True only when the technician confirmed the test (and read its safety notice) in the UI.</summary>
    public bool Confirmed { get; init; }

    /// <summary>Who confirmed the test (for the host log); optional.</summary>
    public string? Technician { get; init; }
}

/// <summary>One ECU's answer to a service $08 test request.</summary>
public sealed record OnBoardTestEcuReply
{
    public string Ecu { get; init; } = "";
    /// <summary>True for a positive response (<c>48 TID ...</c>): the ECU accepted the request.</summary>
    public bool Accepted { get; init; }
    /// <summary>The negative response code when the ECU refused (<c>7F 08 NRC</c>), else null.</summary>
    public byte? NegativeResponseCode { get; init; }
    /// <summary>Plain-language description of the answer for the technician.</summary>
    public string Detail { get; init; } = "";
}

/// <summary>The vehicle's answer to a service $08 test request.</summary>
public sealed record OnBoardTestResult
{
    public byte TestId { get; init; }
    /// <summary>ISO-8601 UTC.</summary>
    public string RequestedAt { get; init; } = Clock.UtcNow;
    /// <summary>Every ECU that answered; empty when none did.</summary>
    public IReadOnlyList<OnBoardTestEcuReply> Replies { get; init; } = Array.Empty<OnBoardTestEcuReply>();
    public bool IsSimulated { get; init; }

    /// <summary>True when at least one ECU accepted the test.</summary>
    public bool Accepted => Replies.Any(r => r.Accepted);
}

/// <summary>A freeze-frame snapshot: capture time + the PIDs captured at that moment.</summary>
public sealed record FreezeFrameData
{
    public string CapturedAt { get; init; } = Clock.UtcNow;
    public IReadOnlyList<PidValue> Pids { get; init; } = Array.Empty<PidValue>();
}

/// <summary>Vehicle identification returned by <c>GetVehicleInfoAsync</c>.</summary>
public sealed record VehicleInfo
{
    public string? Vin { get; init; }
    public ProtocolType Protocol { get; init; }
    public IReadOnlyList<EcuInfo> Ecus { get; init; } = Array.Empty<EcuInfo>();
}

/// <summary>A single ECU/controller discovered on the bus.</summary>
public sealed record EcuInfo
{
    public string Id { get; init; } = "";
    public string? Description { get; init; }
}

/// <summary>Raised per live-data update; carries a single PID reading.</summary>
public sealed class LiveDataUpdateEventArgs : EventArgs
{
    public LiveDataUpdateEventArgs(PidValue value) => Value = value;

    public PidValue Value { get; }
}
