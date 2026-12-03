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
