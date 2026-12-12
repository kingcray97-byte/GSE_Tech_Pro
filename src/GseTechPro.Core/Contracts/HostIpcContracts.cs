using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Contracts;

/// <summary>
/// Wire-level constants for the app↔32-bit device-host named-pipe protocol (ARCHITECTURE.md §1.1,
/// ADR-007). These live in Core so the app, the IPC client in <c>GseTechPro.Devices</c>, and the
/// x86 host all reference the same numbers/names. The byte framing itself (kind byte + length
/// prefix) is implemented in <c>GseTechPro.Devices.Ipc</c>; Core carries the constants and DTOs only
/// and never references <c>System.IO.Pipes</c>.
/// </summary>
public static class HostProtocol
{
    /// <summary>Control-protocol version. The host rejects a mismatched major version on hello.</summary>
    public const int Version = 1;

    /// <summary>
    /// Additive minor version (ADR-015 §9). Bumped when new commands/fields are added without breaking
    /// the major <see cref="Version"/> hello check. The raw-channel commands (<c>open-channel</c>,
    /// <c>send-request</c>, <c>close-channel</c>) arrived in minor 1; a pre-minor peer advertises 0 and
    /// replies <c>unknown_command</c> to them. Minor 2 adds <c>prepare-write</c>, <c>send-write</c>,
    /// <c>write-status</c> and <c>stop-write</c> (ADR-017).
    /// </summary>
    public const int MinorVersion = 2;

    /// <summary>Minor version that introduced the raw-channel commands.</summary>
    public const int RawChannelMinorVersion = 1;

    /// <summary>Minor version that introduced <c>prepare-write</c> / <c>send-write</c>.</summary>
    public const int WriteMinorVersion = 2;

    /// <summary>Pipe name prefix; the app appends a per-session GUID (see <see cref="PipeNamePattern"/>).</summary>
    public const string PipeNamePrefix = "GseTechPro.Devices.Host32";

    /// <summary>Exact pipe name shape the app generates and passes to the host: <c>prefix + "-" + 32 hex chars</c>.</summary>
    public const string PipeNamePattern = PipeNamePrefix + "-{guid:N}";

    /// <summary>Per-launch token length in bytes (32 random bytes → 64 lowercase hex chars).</summary>
    public const int TokenBytes = 32;

    /// <summary>Per-launch token length in hex characters (2 × <see cref="TokenBytes"/>).</summary>
    public const int TokenHexLength = TokenBytes * 2;

    /// <summary>Sanity cap for a single framed payload (JSON or binary), little-endian length prefix.</summary>
    public const int MaxFrameBytes = 16 * 1024 * 1024; // 16 MiB
}

/// <summary>One-byte frame-kind tags that precede the 4-byte LE length prefix on the wire.</summary>
public static class HostFrameKind
{
    /// <summary>UTF-8 JSON (hello, request, response, stream announcement).</summary>
    public const byte Json = 0x01;

    /// <summary>Raw binary payload (e.g. a CAN-capture chunk). Format is declared by a prior JSON stream frame.</summary>
    public const byte Binary = 0x02;

    /// <summary>Reserved for scope sample streaming (Phase 6).</summary>
    public const byte Scope = 0x03;
}

/// <summary>Command names (the <c>command</c> field of a <see cref="HostRequest"/>).</summary>
public static class HostCommands
{
    public const string ListDevices = "list-devices";
    public const string Connect = "connect";
    public const string Disconnect = "disconnect";
    public const string ReadDTCs = "read-dtcs";
    public const string ClearDTCs = "clear-dtcs";
    public const string ReadLiveData = "read-live-data";
    public const string SubscribeLiveData = "subscribe-live-data";
    public const string UnsubscribeLiveData = "unsubscribe-live-data";
    public const string ReadFreezeFrame = "read-freeze-frame";
    public const string ReadReadiness = "read-readiness";
    public const string ReadMonitorTests = "read-monitor-tests";
    public const string ReadOnBoardTestSupport = "read-onboard-test-support";
    public const string RunOnBoardTest = "run-onboard-test";
    public const string GetVehicleInfo = "get-vehicle-info";
    public const string Ping = "ping";
    public const string OpenChannel = "open-channel";
    public const string SendRequest = "send-request";
    public const string CloseChannel = "close-channel";
    public const string PrepareWrite = "prepare-write";
    public const string SendWrite = "send-write";
    public const string WriteStatus = "write-status";
    public const string StopWrite = "stop-write";
}

/// <summary>Error codes returned in <see cref="HostError.Code"/>.</summary>
public static class HostErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string InvalidRequest = "invalid_request";
    public const string UnknownCommand = "unknown_command";
    public const string DeviceNotFound = "device_not_found";
    public const string DeviceNotConnected = "device_not_connected";
    public const string DeviceError = "device_error";
    public const string Unsupported = "unsupported";
    /// <summary>A state-changing command (e.g. <c>clear-dtcs</c>) arrived without the technician's confirmation.</summary>
    public const string ConfirmationRequired = "confirmation_required";
    /// <summary>A write failed one of the host's checks; <see cref="HostError.Detail"/> names it (<see cref="DeviceWriteChecks"/>).</summary>
    public const string PolicyRefused = "policy_refused";
    /// <summary>The vehicle is not in the state the write needs, or a checklist item was not confirmed.</summary>
    public const string PreconditionFailed = "precondition_failed";
    public const string ApprovalExpired = "approval_expired";
    public const string ApprovalReused = "approval_reused";
    public const string Timeout = "timeout";
    public const string Internal = "internal";
}

/// <summary>Stream payload kinds (the <c>kind</c> field of a <see cref="HostStreamFrame"/>).</summary>
public static class HostStreamKinds
{
    public const string LiveData = "live-data";
    public const string Can = "can";
    public const string Scope = "scope";
}

/// <summary>
/// First frame sent by the app after connecting: authenticates the session before any command is
/// dispatched. The host replies with <see cref="HostHelloAck"/> (or an error and closes the pipe).
/// </summary>
public sealed record HostHello
{
    public string Type { get; init; } = "hello";
    public int Version { get; init; } = HostProtocol.Version;
    /// <summary>Additive minor version (see <see cref="HostProtocol.MinorVersion"/>); 0 = pre-minor peer.</summary>
    public int MinorVersion { get; init; }
    /// <summary>Per-launch token (lowercase hex).</summary>
    public string Token { get; init; } = "";
    public string Client { get; init; } = "GseTechPro.App";
    public string ClientVersion { get; init; } = "";
}

/// <summary>Host's reply to <see cref="HostHello"/>.</summary>
public sealed record HostHelloAck
{
    public string Type { get; init; } = "hello-ack";
    public bool Accepted { get; init; }
    public string? HostVersion { get; init; }
    /// <summary>Additive minor version (see <see cref="HostProtocol.MinorVersion"/>); 0 = pre-minor peer.</summary>
    public int MinorVersion { get; init; }
    /// <summary>Set to <see cref="HostErrorCodes.Unauthorized"/> (or a version code) when rejected.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Request envelope from the app to the host. <c>Params</c> is command-specific (see the typed
/// param records below). <c>Id</c> is a client-generated correlation id echoed in the response.
/// </summary>
public sealed record HostRequest
{
    public string Type { get; init; } = "request";
    public string Id { get; init; } = System.Guid.NewGuid().ToString("D");
    public string Command { get; init; } = "";
    public object? Params { get; init; }
}

/// <summary>Response envelope from the host to the app. <c>Error</c> is present iff <c>Ok</c> is false.</summary>
public sealed record HostResponse
{
    public string Type { get; init; } = "response";
    public string Id { get; init; } = "";
    public bool Ok { get; init; }
    public object? Result { get; init; }
    public HostError? Error { get; init; }
}

/// <summary>Structured error in a <see cref="HostResponse"/>.</summary>
public sealed record HostError
{
    public string Code { get; init; } = HostErrorCodes.Internal;
    public string Message { get; init; } = "";
    public string? Detail { get; init; }
}

/// <summary>
/// Push frame from the host to the app (not correlated to a request id). For <c>Kind</c> ==
/// <see cref="HostStreamKinds.LiveData"/>, <c>Payload</c> is a <see cref="LiveDataStreamPayload"/>.
/// </summary>
public sealed record HostStreamFrame
{
    public string Type { get; init; } = "stream";
    /// <summary>Subscription id returned by <c>subscribe-live-data</c>.</summary>
    public string StreamId { get; init; } = "";
    public string Kind { get; init; } = HostStreamKinds.LiveData;
    public object? Payload { get; init; }
}

/// <summary>An installed/attached device as reported by <c>list-devices</c>.</summary>
public sealed record DeviceInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Device class, one of <see cref="DeviceKinds"/> ("j2534" | "rp1210" | "simulator" | "ecom").</summary>
    public string Kind { get; init; } = "";
    public IReadOnlyList<ProtocolType> Protocols { get; init; } = Array.Empty<ProtocolType>();
    public bool IsSimulated { get; init; }
}

/// <summary>
/// Device-class codes for <see cref="DeviceInfo.Kind"/>. Kept as strings (matching the
/// <see cref="HostStreamKinds"/> pattern) rather than an enum: <see cref="DeviceInfo.Kind"/> is a
/// string on the wire (ADR-007) and these values must round-trip losslessly between the host's
/// <c>list-devices</c>, the app's VCI settings (<see cref="DefaultVciSelection.Kind"/>), and any
/// future device class added by device-comms. An enum would add a mapping layer with no benefit here.
/// </summary>
public static class DeviceKinds
{
    /// <summary>J2534 pass-thru (light-duty OBD-II, e.g. TOPDON RLink X3).</summary>
    public const string J2534 = "j2534";

    /// <summary>RP1210 heavy-duty adapter (e.g. Nexiq USB-Link, Noregon DLA+).</summary>
    public const string Rp1210 = "rp1210";

    /// <summary>The built-in simulator (always present; simulator-first rule).</summary>
    public const string Simulator = "simulator";

    /// <summary>ECOM CAN-to-USB adapter, opened in the 64-bit app itself (J1939 only).</summary>
    public const string Ecom = "ecom";
}

// ---- Command parameter/result records (typed shapes for Params/Result) ----

public sealed record ListDevicesResult
{
    public IReadOnlyList<DeviceInfo> Devices { get; init; } = Array.Empty<DeviceInfo>();
}

public sealed record ConnectParams
{
    public string DeviceId { get; init; } = "";
    /// <summary>Protocol to negotiate; null = device auto-selects its default.</summary>
    public ProtocolType? Protocol { get; init; }
}

public sealed record ConnectResult
{
    public ProtocolType Protocol { get; init; }
}

/// <summary>Empty acknowledgment for <c>disconnect</c> and <c>unsubscribe-live-data</c>.</summary>
public sealed record HostAck
{
    public bool Acknowledged { get; init; } = true;
}

public sealed record ReadDTCsResult
{
    public IReadOnlyList<DtcReadout> Dtcs { get; init; } = Array.Empty<DtcReadout>();
}

/// <summary>
/// Parameters for <c>clear-dtcs</c> and <see cref="Abstractions.IDiagnosticAdapter.ClearDTCsAsync"/>.
/// Clearing codes erases the MIL, active/pending codes, freeze frame and readiness status, so every
/// adapter and the host refuse the request unless <see cref="Confirmed"/> is true. Only set it after
/// the technician answers "Yes" to the clear-codes confirmation dialog. A request with no params
/// deserializes to <c>Confirmed = false</c> and is refused with <see cref="HostErrorCodes.ConfirmationRequired"/>.
/// </summary>
public sealed record ClearDTCsParams
{
    /// <summary>True only when the technician confirmed the clear in the UI.</summary>
    public bool Confirmed { get; init; }

    /// <summary>Who confirmed the clear (for the host log); optional.</summary>
    public string? Technician { get; init; }
}

public sealed record ClearDTCsResult
{
    /// <summary>Number of active/pending codes cleared (0 when there were none).</summary>
    public int Cleared { get; init; }
}

public sealed record ReadLiveDataParams
{
    /// <summary>PID names to read; empty = adapter's default set.</summary>
    public IReadOnlyList<string> PidNames { get; init; } = Array.Empty<string>();
}

public sealed record ReadLiveDataResult
{
    public IReadOnlyList<PidValue> Pids { get; init; } = Array.Empty<PidValue>();
}

public sealed record SubscribeLiveDataParams
{
    public IReadOnlyList<string> PidNames { get; init; } = Array.Empty<string>();
    /// <summary>Target update period in milliseconds (adapter may coalesce).</summary>
    public int IntervalMs { get; init; } = 100;
}

public sealed record SubscribeLiveDataResult
{
    public string StreamId { get; init; } = "";
}

public sealed record UnsubscribeLiveDataParams
{
    public string StreamId { get; init; } = "";
}

public sealed record ReadFreezeFrameResult
{
    public FreezeFrameData? FreezeFrame { get; init; }
}

public sealed record ReadReadinessResult
{
    public ReadinessReport? Readiness { get; init; }
}

public sealed record ReadMonitorTestsResult
{
    public MonitorTestReport? Report { get; init; }
}

public sealed record ReadOnBoardTestSupportResult
{
    public OnBoardTestSupportReport? Support { get; init; }
}

public sealed record RunOnBoardTestResult
{
    public OnBoardTestResult Result { get; init; } = new();
}

public sealed record GetVehicleInfoResult
{
    public VehicleInfo VehicleInfo { get; init; } = new();
}

public sealed record PingResult
{
    public string Pong { get; init; } = "pong";
    public long UptimeMs { get; init; }
}

// ---- Raw diagnostic channel (ADR-015 §9) ----

public sealed record OpenChannelParams
{
    public string DeviceId { get; init; } = "";
    public ProtocolType Protocol { get; init; }
    /// <summary>CAN identifier to send the physical request to; null when unknown.</summary>
    public uint? RequestId { get; init; }
    /// <summary>CAN identifier the ECU responds on; null = derive from request id.</summary>
    public uint? ResponseId { get; init; }
    /// <summary>True when the CAN ids are 29-bit (J1939).</summary>
    public bool IsExtended { get; init; }
    /// <summary>J1939 destination address; null when unknown.</summary>
    public byte? TargetAddress { get; init; }
    /// <summary>J1939 source address; null when unknown.</summary>
    public byte? SourceAddress { get; init; }
}

public sealed record OpenChannelResult
{
    public string ChannelId { get; init; } = "";
    public bool IsSimulated { get; init; }
}

public sealed record SendRequestParams
{
    public string ChannelId { get; init; } = "";
    /// <summary>Raw request payload, base64-encoded over the JSON control channel.</summary>
    public string PayloadBase64 { get; init; } = "";
    /// <summary>Response wait budget in milliseconds (the host may still return a negative response earlier).</summary>
    public int TimeoutMs { get; init; } = 3000;
}

public sealed record SendRequestResult
{
    /// <summary>True when the response is positive (see <see cref="DataBase64"/>); false = negative.</summary>
    public bool IsPositive { get; init; }
    /// <summary>Positive response payload, base64-encoded; null when negative.</summary>
    public string? DataBase64 { get; init; }
    /// <summary>Decoded negative response; null when positive.</summary>
    public DiagnosticNegativeResponse? Negative { get; init; }
    public bool IsSimulated { get; init; }
}

public sealed record CloseChannelParams
{
    public string ChannelId { get; init; } = "";
}

/// <summary>Payload for a <see cref="HostStreamFrame"/> of kind <see cref="HostStreamKinds.LiveData"/>.</summary>
public sealed record LiveDataStreamPayload
{
    /// <summary>A batch of one or more PID readings captured at (approximately) the same instant.</summary>
    public IReadOnlyList<PidValue> Pids { get; init; } = Array.Empty<PidValue>();
}
