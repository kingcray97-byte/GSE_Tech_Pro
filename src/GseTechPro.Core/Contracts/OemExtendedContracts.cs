namespace GseTechPro.Core.Contracts;

// Package format 2 (ADR-015 §11): optional sections for automotive OEM data. Each section is a
// list-shaped JSON file next to ecus.json. A package that carries any of them must declare
// format_version 2. All fields the source does not give stay null/empty (AGENTS.md rule 5). These
// records only *describe* data; the engine decides what it will ever send, through UdsPolicy and the
// safety gate (ADR-015 §5). Kinds are string constants, not enums, so a newer packager value is a
// validation message rather than a JSON parse failure.

/// <summary>How a record's data was obtained. Lets the UI and the engine tell checked data from guesses.</summary>
public static class OemConfidence
{
    /// <summary>Read as stored in an OEM data source (manual, ODX, OEM tool database).</summary>
    public const string Source = "source";

    /// <summary>Computed by a rule in the extraction (for example request id = 0x700 + module address).</summary>
    public const string Derived = "derived";

    /// <summary>Seen on a real vehicle bus (capture).</summary>
    public const string Observed = "observed";

    /// <summary>Origin not checked. The default.</summary>
    public const string Unverified = "unverified";

    /// <summary>Every allowed value.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Source, Derived, Observed, Unverified };
}

/// <summary>Physical network kinds for <see cref="OemNetwork.Kind"/>.</summary>
public static class OemNetworkKinds
{
    /// <summary>Every allowed value.</summary>
    public static readonly IReadOnlyList<string> All = new[]
    {
        "can", "can_fd", "lin", "k_line", "j1850", "j1708", "flexray", "most", "ethernet", "other",
    };
}

/// <summary>One vehicle network/bus and the ECUs reachable on it (<c>topology.json</c>).</summary>
public sealed record OemNetwork
{
    /// <summary>Stable network id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name, e.g. "HS-CAN (diagnostic)"; null when unknown.</summary>
    public string? Name { get; init; }

    /// <summary>Physical kind (see <see cref="OemNetworkKinds"/>); null when the source does not say.</summary>
    public string? Kind { get; init; }

    /// <summary>OEM transport/protocol name as the source spells it (e.g. "GMLAN_11", "ISO15765"); null when unknown.</summary>
    public string? Transport { get; init; }

    /// <summary>Bit rate in bit/s; null when unknown.</summary>
    public int? Bitrate { get; init; }

    /// <summary>True when the network uses 29-bit CAN identifiers.</summary>
    public bool IsExtended { get; init; }

    /// <summary>Functional (broadcast) request CAN id; null when unknown.</summary>
    public uint? FunctionalRequestId { get; init; }

    /// <summary>ECU id of the gateway that bridges this network to the diagnostic connector; null when direct or unknown.</summary>
    public string? GatewayEcuId { get; init; }

    /// <summary>Platforms/vehicle projects this network layout applies to (e.g. "B299_EU"); empty = all in the package.</summary>
    public IReadOnlyList<string> Platforms { get; init; } = Array.Empty<string>();

    /// <summary>ECUs on this network with their addressing on it.</summary>
    public IReadOnlyList<OemNetworkNode> Nodes { get; init; } = Array.Empty<OemNetworkNode>();

    /// <summary>One of <see cref="OemConfidence"/>.</summary>
    public string Confidence { get; init; } = OemConfidence.Unverified;

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>One ECU on an <see cref="OemNetwork"/>.</summary>
public sealed record OemNetworkNode
{
    /// <summary>ECU id from <c>ecus.json</c>.</summary>
    public string EcuId { get; init; } = "";

    /// <summary>Physical request CAN id on this network; null when unknown.</summary>
    public uint? RequestId { get; init; }

    /// <summary>Response CAN id on this network; null when unknown.</summary>
    public uint? ResponseId { get; init; }

    /// <summary>OEM module/diagnostic address (e.g. VW address word 0x01); null when not used.</summary>
    public int? DiagAddress { get; init; }

    /// <summary>Overrides the network's confidence for this node; null = same as the network.</summary>
    public string? Confidence { get; init; }

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>Coding kinds for <see cref="OemCodingDefinition.Kind"/>.</summary>
public static class OemCodingKinds
{
    /// <summary>Every allowed value.</summary>
    public static readonly IReadOnlyList<string> All = new[] { "long_coding", "short_coding", "adaptation", "did_write" };
}

/// <summary>
/// One ECU coding/configuration block (<c>coding.json</c>), written with UDS 0x2E. A definition with
/// a null <see cref="Did"/> or no fields is documentation only and is never offered for writing.
/// </summary>
public sealed record OemCodingDefinition
{
    /// <summary>Stable id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>ECU id from <c>ecus.json</c>.</summary>
    public string EcuId { get; init; } = "";

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>One of <see cref="OemCodingKinds"/>.</summary>
    public string Kind { get; init; } = "long_coding";

    /// <summary>Data identifier the block is read/written with; null when unknown.</summary>
    public int? Did { get; init; }

    /// <summary>OEM adaptation channel number; null when not used.</summary>
    public int? AdaptationChannel { get; init; }

    /// <summary>Length of the coding value in bytes; null when unknown.</summary>
    public int? LengthBytes { get; init; }

    /// <summary>Diagnostic session (UDS 0x10 sub-function) needed to write; null when unknown.</summary>
    public int? Session { get; init; }

    /// <summary>True when the ECU needs SecurityAccess (0x27) before writing; null when unknown.</summary>
    public bool? RequiresSecurityAccess { get; init; }

    /// <summary>Bit-level meaning of the value.</summary>
    public IReadOnlyList<OemCodingField> Fields { get; init; } = Array.Empty<OemCodingField>();

    /// <summary>Platforms/vehicle projects this applies to; empty = all.</summary>
    public IReadOnlyList<string> Platforms { get; init; } = Array.Empty<string>();

    /// <summary>Capability the manifest must declare (normally "ecu_coding").</summary>
    public string RequiredCapability { get; init; } = "ecu_coding";

    /// <summary>Safety-warning references shown before writing. At least one is required.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    /// <summary>One of <see cref="OemConfidence"/>.</summary>
    public string Confidence { get; init; } = OemConfidence.Unverified;

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>One bit field inside an <see cref="OemCodingDefinition"/> value.</summary>
public sealed record OemCodingField
{
    /// <summary>Field name, e.g. "Front fog lights installed".</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>Zero-based byte index in the value.</summary>
    public int ByteIndex { get; init; }

    /// <summary>Zero-based bit offset inside the byte (0 = least significant).</summary>
    public int BitOffset { get; init; }

    /// <summary>Width in bits (1-32).</summary>
    public int BitLength { get; init; } = 1;

    /// <summary>Named values; empty for a plain number or a single flag.</summary>
    public IReadOnlyList<OemPidEnumValue> Choices { get; init; } = Array.Empty<OemPidEnumValue>();
}

/// <summary>Allowed values of <see cref="OemActuatorTest.Method"/> and <see cref="OemActuatorTest.ControlOptions"/>.</summary>
public static class OemActuatorKinds
{
    /// <summary>Allowed methods: InputOutputControlByIdentifier (0x2F) or RoutineControl (0x31).</summary>
    public static readonly IReadOnlyList<string> Methods = new[] { "io_control", "routine" };

    /// <summary>Allowed control options.</summary>
    public static readonly IReadOnlyList<string> ControlOptions = new[]
    {
        "return_control_to_ecu", "reset_to_default", "freeze_current_state", "short_term_adjustment",
        "start_routine", "stop_routine", "request_results",
    };
}

/// <summary>
/// One bi-directional control / actuator test (<c>actuators.json</c>). The engine sends it only through
/// the safety gate; an entry with no <see cref="Did"/>/<see cref="RoutineId"/> is documentation only.
/// </summary>
public sealed record OemActuatorTest
{
    /// <summary>Stable id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>ECU id from <c>ecus.json</c>.</summary>
    public string EcuId { get; init; } = "";

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>"io_control" (0x2F) or "routine" (0x31).</summary>
    public string Method { get; init; } = "io_control";

    /// <summary>Data identifier for io_control; null when unknown or not used.</summary>
    public int? Did { get; init; }

    /// <summary>Routine identifier for routine; null when unknown or not used.</summary>
    public int? RoutineId { get; init; }

    /// <summary>Control options the ECU supports (see <see cref="OemActuatorKinds.ControlOptions"/>).</summary>
    public IReadOnlyList<string> ControlOptions { get; init; } = Array.Empty<string>();

    /// <summary>Control-state / routine-option parameters.</summary>
    public IReadOnlyList<OemServiceParameter> Parameters { get; init; } = Array.Empty<OemServiceParameter>();

    /// <summary>Longest time the engine may hold the control before returning it to the ECU; null = unknown.</summary>
    public int? MaxDurationSeconds { get; init; }

    /// <summary>Engine state needed (<see cref="OemEngineStates"/>); null = engine off.</summary>
    public string? EngineState { get; init; }

    /// <summary>True when the test affects emissions controls: documentation only, never run (ADR-017 §6).</summary>
    public bool? EmissionsRelated { get; init; }

    /// <summary>Conditions to meet first (engine off, park brake on, …), as written in the source.</summary>
    public IReadOnlyList<string> Preconditions { get; init; } = Array.Empty<string>();

    /// <summary>Diagnostic session (UDS 0x10 sub-function) needed; null when unknown.</summary>
    public int? Session { get; init; }

    /// <summary>True when SecurityAccess (0x27) is needed first; null when unknown.</summary>
    public bool? RequiresSecurityAccess { get; init; }

    /// <summary>Capability the manifest must declare (normally "actuator_test").</summary>
    public string RequiredCapability { get; init; } = "actuator_test";

    /// <summary>Safety-warning references shown before running. At least one is required.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    /// <summary>One of <see cref="OemConfidence"/>.</summary>
    public string Confidence { get; init; } = OemConfidence.Unverified;

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>Allowed values of <see cref="OemResetService.Purpose"/> and <see cref="OemResetService.Method"/>.</summary>
public static class OemResetKinds
{
    /// <summary>What the reset is for.</summary>
    public static readonly IReadOnlyList<string> Purposes = new[]
    {
        "ecu_reset", "service_interval", "adaptation_reset", "relearn", "battery_registration",
        "regeneration", "calibration", "other",
    };

    /// <summary>How it is carried out: ECUReset (0x11), RoutineControl (0x31), WriteDataByIdentifier (0x2E) or a manual procedure.</summary>
    public static readonly IReadOnlyList<string> Methods = new[] { "ecu_reset", "routine", "did_write", "procedure" };
}

/// <summary>
/// One reset / relearn / service function (<c>resets.json</c>). An entry whose method's identifier is
/// null is documentation only.
/// </summary>
public sealed record OemResetService
{
    /// <summary>Stable id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>ECU id from <c>ecus.json</c>; null for a vehicle-level function.</summary>
    public string? EcuId { get; init; }

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>One of <see cref="OemResetKinds.Purposes"/>.</summary>
    public string Purpose { get; init; } = "other";

    /// <summary>One of <see cref="OemResetKinds.Methods"/>.</summary>
    public string Method { get; init; } = "procedure";

    /// <summary>ECUReset sub-function for method ecu_reset; null when unknown.</summary>
    public int? ResetType { get; init; }

    /// <summary>Routine identifier for method routine; null when unknown.</summary>
    public int? RoutineId { get; init; }

    /// <summary>Data identifier for method did_write; null when unknown.</summary>
    public int? Did { get; init; }

    /// <summary>Hex bytes written for method did_write (e.g. "00 00"); null when unknown.</summary>
    public string? DataHex { get; init; }

    /// <summary>Procedure id (<c>procedures/&lt;id&gt;.json</c>) for method procedure; null when none.</summary>
    public string? ProcedureId { get; init; }

    /// <summary>Conditions to meet first, as written in the source.</summary>
    public IReadOnlyList<string> Preconditions { get; init; } = Array.Empty<string>();

    /// <summary>Diagnostic session needed; null when unknown.</summary>
    public int? Session { get; init; }

    /// <summary>True when SecurityAccess (0x27) is needed first; null when unknown.</summary>
    public bool? RequiresSecurityAccess { get; init; }

    /// <summary>
    /// For a routine: longest time it may run. The engine keeps the diagnostic session open that long, then stops the
    /// routine. Null = the engine only starts it.
    /// </summary>
    public int? MaxDurationSeconds { get; init; }

    /// <summary>Engine state needed (<see cref="OemEngineStates"/>); null = engine off.</summary>
    public string? EngineState { get; init; }

    /// <summary>True when the function affects emissions controls: documentation only, never run (ADR-017 §6).</summary>
    public bool? EmissionsRelated { get; init; }

    /// <summary>Platforms/vehicle projects this applies to; empty = all.</summary>
    public IReadOnlyList<string> Platforms { get; init; } = Array.Empty<string>();

    /// <summary>Capability the manifest must declare (normally "reset_services").</summary>
    public string RequiredCapability { get; init; } = "reset_services";

    /// <summary>Safety-warning references shown before running. At least one is required.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    /// <summary>One of <see cref="OemConfidence"/>.</summary>
    public string Confidence { get; init; } = OemConfidence.Unverified;

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>Allowed values of <see cref="OemCanSignal.ByteOrder"/> and <see cref="OemPid.ByteOrder"/>.</summary>
public static class OemByteOrders
{
    /// <summary>Intel order (DBC <c>@1</c>): the start bit is the least significant bit.</summary>
    public const string LittleEndian = "little_endian";

    /// <summary>Motorola order (DBC <c>@0</c>): the start bit is the most significant bit, DBC bit numbering.</summary>
    public const string BigEndian = "big_endian";

    /// <summary>Every allowed value.</summary>
    public static readonly IReadOnlyList<string> All = new[] { LittleEndian, BigEndian };
}

/// <summary>
/// One broadcast CAN message and its signals (<c>signals.json</c>, ADR-015 §11). Read-only: the engine
/// only decodes frames it sees on the bus and never sends these.
/// </summary>
public sealed record OemCanMessage
{
    /// <summary>Stable id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>Message name as the source gives it (e.g. "WHEEL_SPEEDS"); null when unnamed.</summary>
    public string? Name { get; init; }

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>CAN arbitration id.</summary>
    public uint CanId { get; init; }

    /// <summary>True for a 29-bit identifier.</summary>
    public bool IsExtended { get; init; }

    /// <summary>Payload length in bytes (CAN 0-8, CAN FD up to 64); null when unknown.</summary>
    public int? LengthBytes { get; init; }

    /// <summary>Cycle time in milliseconds; null when unknown or event driven.</summary>
    public int? CycleTimeMs { get; init; }

    /// <summary>Network id from <c>topology.json</c>; null when unknown.</summary>
    public string? NetworkId { get; init; }

    /// <summary>ECU id from <c>ecus.json</c> that sends the message; null when unknown.</summary>
    public string? TransmitterEcuId { get; init; }

    /// <summary>Signals packed in the payload; empty when only the id is known.</summary>
    public IReadOnlyList<OemCanSignal> Signals { get; init; } = Array.Empty<OemCanSignal>();

    /// <summary>Platforms/vehicle models this message applies to; empty = all in the package.</summary>
    public IReadOnlyList<string> Platforms { get; init; } = Array.Empty<string>();

    /// <summary>One of <see cref="OemConfidence"/>.</summary>
    public string Confidence { get; init; } = OemConfidence.Unverified;

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>One signal inside an <see cref="OemCanMessage"/> (DBC semantics). Physical = raw * scale + offset.</summary>
public sealed record OemCanSignal
{
    /// <summary>Signal name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>Start bit, DBC numbering (byte * 8 + bit, bit 0 = least significant).</summary>
    public int StartBit { get; init; }

    /// <summary>Width in bits (1-64).</summary>
    public int BitLength { get; init; } = 1;

    /// <summary>One of <see cref="OemByteOrders"/>.</summary>
    public string ByteOrder { get; init; } = OemByteOrders.LittleEndian;

    /// <summary>True when the raw value is two's complement.</summary>
    public bool IsSigned { get; init; }

    /// <summary>Multiplier.</summary>
    public double Scale { get; init; } = 1;

    /// <summary>Offset.</summary>
    public double Offset { get; init; }

    /// <summary>Smallest physical value; null when unknown.</summary>
    public double? Minimum { get; init; }

    /// <summary>Largest physical value; null when unknown.</summary>
    public double? Maximum { get; init; }

    /// <summary>Unit; null when unknown.</summary>
    public string? Unit { get; init; }

    /// <summary>Named raw values; empty when none.</summary>
    public IReadOnlyList<OemPidEnumValue> EnumValues { get; init; } = Array.Empty<OemPidEnumValue>();

    /// <summary>True when this signal selects which multiplexed signals are present.</summary>
    public bool IsMultiplexer { get; init; }

    /// <summary>Multiplexer value this signal is present for; null when not multiplexed.</summary>
    public long? MultiplexValue { get; init; }
}
