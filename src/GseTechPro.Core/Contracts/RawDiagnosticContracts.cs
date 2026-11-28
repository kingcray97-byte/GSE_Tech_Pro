using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Contracts;

/// <summary>
/// UDS (ISO 14229-1) diagnostic service identifiers implemented by the compiled engine (ADR-015 §5).
/// The engine, not the package, is the only place that issues bus writes; these constants are the
/// whitelist the <see cref="UdsPolicy"/> classifies. A service outside these is <see cref="OemServiceSafetyClass.Unknown"/>.
/// </summary>
public static class UdsServices
{
    // Read-only default (no gate).
    public const byte DiagnosticSessionControl = 0x10;
    public const byte TesterPresent = 0x3E;
    public const byte ReadDtcInformation = 0x19;
    public const byte ReadDataByIdentifier = 0x22;

    // State-changing (require the gate).
    public const byte EcuReset = 0x11;
    public const byte ClearDiagnosticInformation = 0x14;
    public const byte SecurityAccess = 0x27;
    public const byte WriteDataByIdentifier = 0x2E;
    public const byte InputOutputControlByIdentifier = 0x2F;
    public const byte RoutineControl = 0x31;
}

/// <summary>
/// UDS negative response codes (ISO 14229-1 Annex A) that the engine decodes into
/// <see cref="DiagnosticNegativeResponse"/>. Not exhaustive; unknown codes round-trip as their hex
/// value with a null name.
/// </summary>
public static class UdsNrc
{
    public const byte ServiceNotSupported = 0x11;
    public const byte SubFunctionNotSupported = 0x12;
    public const byte IncorrectMessageLengthOrInvalidFormat = 0x13;
    public const byte ConditionsNotCorrect = 0x22;
    public const byte RequestSequenceError = 0x24;
    public const byte RequestOutOfRange = 0x31;
    public const byte SecurityAccessDenied = 0x33;
    public const byte InvalidKey = 0x35;
    public const byte ExceedNumberOfAttempts = 0x36;
    public const byte RequiredTimeDelayNotExpired = 0x37;
    public const byte GeneralProgrammingFailure = 0x72;
    public const byte RequestCorrectlyReceivedResponsePending = 0x78;

    /// <summary>Returns the standard name for a known NRC, or null when it is not in the table.</summary>
    public static string? GetName(byte nrc) => nrc switch
    {
        ServiceNotSupported => "serviceNotSupported",
        SubFunctionNotSupported => "subFunctionNotSupported",
        IncorrectMessageLengthOrInvalidFormat => "incorrectMessageLengthOrInvalidFormat",
        ConditionsNotCorrect => "conditionsNotCorrect",
        RequestSequenceError => "requestSequenceError",
        RequestOutOfRange => "requestOutOfRange",
        SecurityAccessDenied => "securityAccessDenied",
        InvalidKey => "invalidKey",
        ExceedNumberOfAttempts => "exceedNumberOfAttempts",
        RequiredTimeDelayNotExpired => "requiredTimeDelayNotExpired",
        GeneralProgrammingFailure => "generalProgrammingFailure",
        RequestCorrectlyReceivedResponsePending => "requestCorrectlyReceivedResponsePending",
        _ => null,
    };
}

/// <summary>
/// How to open a raw diagnostic channel to one ECU (ADR-015 §9). All addressing fields are nullable:
/// an OEM package below tier 2 may not know them (rule 5), and the engine/simulator derives what it
/// can. Protocol is always required.
/// </summary>
public sealed record DiagnosticChannelAddressing
{
    /// <summary>Bus protocol to use (UDS, J1939, J1708, …).</summary>
    public ProtocolType Protocol { get; init; }

    /// <summary>Device id to open the channel on (matches <see cref="DeviceInfo.Id"/>); empty = default.</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>CAN identifier to send the physical request to (UDS); null when unknown.</summary>
    public uint? RequestId { get; init; }

    /// <summary>CAN identifier the ECU responds on; null = derive from <see cref="RequestId"/>.</summary>
    public uint? ResponseId { get; init; }

    /// <summary>True when the CAN ids are 29-bit (J1939); false for 11-bit.</summary>
    public bool IsExtended { get; init; }

    /// <summary>J1939 destination address; null when unknown.</summary>
    public byte? TargetAddress { get; init; }

    /// <summary>J1939 source address; null when unknown.</summary>
    public byte? SourceAddress { get; init; }

    /// <summary>ECU id from <see cref="OemEcu.Id"/> / <see cref="EcuInfo.Id"/> when known.</summary>
    public string? EcuId { get; init; }
}

/// <summary>A handle to an open raw channel, returned by <c>open-channel</c>.</summary>
public sealed record DiagnosticChannelHandle
{
    /// <summary>Channel id to pass to <c>send-request</c>/<c>close-channel</c>.</summary>
    public string ChannelId { get; init; } = "";

    /// <summary>Device the channel is open on (matches <see cref="DeviceInfo.Id"/>).</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>Negotiated protocol.</summary>
    public ProtocolType Protocol { get; init; }

    /// <summary>True when the channel serves simulated data (provenance, ADR-007).</summary>
    public bool IsSimulated { get; init; }
}

/// <summary>
/// The outcome of a raw request: either a positive response (request SID + 0x40 …) or a UDS negative
/// response, plus provenance. A single shape so the IPC client and host agree.
/// </summary>
public sealed record RawDiagnosticResponse
{
    /// <summary>Positive response payload (SID + 0x40 …); empty when <see cref="IsNegative"/>.</summary>
    public byte[] Data { get; init; } = Array.Empty<byte>();

    /// <summary>True when this is a negative response (see <see cref="Negative"/>).</summary>
    public bool IsNegative { get; init; }

    /// <summary>The decoded negative response, or null when positive.</summary>
    public DiagnosticNegativeResponse? Negative { get; init; }

    /// <summary>True when the response came from the simulator (provenance, ADR-007).</summary>
    public bool IsSimulated { get; init; }
}

/// <summary>A UDS negative response: the service that returned it and its NRC.</summary>
public sealed record DiagnosticNegativeResponse
{
    /// <summary>Request service id that returned the NRC.</summary>
    public byte ServiceId { get; init; }

    /// <summary>Negative response code (ISO 14229-1 Annex A, see <see cref="UdsNrc"/>).</summary>
    public byte Nrc { get; init; }

    /// <summary>Standard NRC name when known (see <see cref="UdsNrc.GetName"/>); otherwise the hex code as text.</summary>
    public string Name { get; init; } = "";

    /// <summary>True when the response came from the simulator (provenance, ADR-007).</summary>
    public bool IsSimulated { get; init; }
}

/// <summary>Input to the safety policy check (<see cref="UdsPolicy.Check"/>).</summary>
public sealed record UdsPolicyRequest
{
    /// <summary>The UDS service id being requested (see <see cref="UdsServices"/>).</summary>
    public byte ServiceId { get; init; }

    /// <summary>Capabilities declared by the requesting package's manifest.</summary>
    public IReadOnlyList<string> PackageCapabilities { get; init; } = Array.Empty<string>();

    /// <summary>Capability a state-changing service requires; null for read-only services.</summary>
    public string? RequiredCapability { get; init; }

    /// <summary>App-level policy switch that permits state-changing requests.</summary>
    public bool AppPolicyAllowsStateChanging { get; init; }

    /// <summary>True when a safety-warning reference is attached to the service template.</summary>
    public bool HasSafetyWarning { get; init; }

    /// <summary>True when the user has explicitly confirmed this specific request.</summary>
    public bool UserConfirmed { get; init; }
}

/// <summary>Outcome of the safety policy check (<see cref="UdsPolicy.Check"/>).</summary>
public sealed record UdsPolicyDecision
{
    /// <summary>True when the request may be issued.</summary>
    public bool Allowed { get; init; }

    /// <summary>True when the request needs an explicit user confirmation before issuing.</summary>
    public bool RequiresConfirmation { get; init; }

    /// <summary>The service's safety classification.</summary>
    public OemServiceSafetyClass Classification { get; init; } = OemServiceSafetyClass.Unknown;

    /// <summary>Human-readable reason (allowed reason or why it was refused).</summary>
    public string Reason { get; init; } = "";

    /// <summary>Which gate conditions failed (empty when allowed), e.g. "capability", "app_policy".</summary>
    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Pure, deterministic safety policy over <see cref="UdsServices"/> (ADR-015 §5). Shared by the host
/// (which enforces it before writing the bus), the app (which gates the UI), and the package
/// validator. A package can request a capability but never grant itself one; read-only services need
/// no capability, and anything outside the whitelist is refused.
/// </summary>
public static class UdsPolicy
{
    /// <summary>Classifies a service id as read-only, state-changing, or unknown (not whitelisted).</summary>
    public static OemServiceSafetyClass Classify(byte serviceId) => serviceId switch
    {
        UdsServices.DiagnosticSessionControl or
        UdsServices.TesterPresent or
        UdsServices.ReadDtcInformation or
        UdsServices.ReadDataByIdentifier => OemServiceSafetyClass.ReadOnly,

        UdsServices.EcuReset or
        UdsServices.ClearDiagnosticInformation or
        UdsServices.SecurityAccess or
        UdsServices.WriteDataByIdentifier or
        UdsServices.InputOutputControlByIdentifier or
        UdsServices.RoutineControl => OemServiceSafetyClass.StateChanging,

        _ => OemServiceSafetyClass.Unknown,
    };

    /// <summary>First and last SAE J1979 / ISO 15031-5 OBD II mode ($01–$0A).</summary>
    public const byte FirstObdMode = 0x01;
    public const byte LastObdMode = 0x0A;

    /// <summary>
    /// True for an SAE J1979 OBD II mode byte ($01–$0A). These are never sent on a raw channel, on
    /// any protocol (ADR-015 §5a): OBD II is served only by the built-in adapter path
    /// (<c>IDiagnosticAdapter</c> / <c>Obd2Decoder</c>), so mode $04 (clear) always goes through the
    /// clear-DTCs confirmation and mode $08 (on-board control) is never reachable. They classify as
    /// <see cref="OemServiceSafetyClass.Unknown"/>, which no package capability can unlock.
    /// </summary>
    public static bool IsObdMode(byte serviceId) => serviceId is >= FirstObdMode and <= LastObdMode;

    /// <summary>True when <paramref name="serviceId"/> is in the read-only whitelist.</summary>
    public static bool IsReadOnly(byte serviceId) => Classify(serviceId) == OemServiceSafetyClass.ReadOnly;

    /// <summary>True when <paramref name="serviceId"/> is a state-changing service.</summary>
    public static bool IsStateChanging(byte serviceId) => Classify(serviceId) == OemServiceSafetyClass.StateChanging;

    /// <summary>
    /// Evaluates the gate for a request. Read-only services are always allowed (no confirmation);
    /// state-changing services require, in order: a declared package capability, an app policy that
    /// allows state-changing requests, an attached safety warning, and a user confirmation.
    /// </summary>
    public static UdsPolicyDecision Check(UdsPolicyRequest request)
    {
        var classification = Classify(request.ServiceId);
        switch (classification)
        {
            case OemServiceSafetyClass.ReadOnly:
                return new UdsPolicyDecision
                {
                    Allowed = true,
                    RequiresConfirmation = false,
                    Classification = classification,
                    Reason = "Read-only service.",
                };

            case OemServiceSafetyClass.Unknown:
                return new UdsPolicyDecision
                {
                    Allowed = false,
                    Classification = classification,
                    Reason = IsObdMode(request.ServiceId)
                        ? $"OBD II mode ${request.ServiceId:X2} is not allowed on raw channels; use the built-in OBD II functions (ADR-015 §5a)."
                        : $"Service 0x{request.ServiceId:X2} is not in the engine whitelist.",
                };

            default: // StateChanging
            {
                var missing = new List<string>(4);
                var hasCapability = request.RequiredCapability is not null
                    && Contains(request.PackageCapabilities, request.RequiredCapability);

                if (!hasCapability)
                    missing.Add("capability");
                if (!request.AppPolicyAllowsStateChanging)
                    missing.Add("app_policy");
                if (!request.HasSafetyWarning)
                    missing.Add("safety_warning");
                if (!request.UserConfirmed)
                    missing.Add("user_confirmation");

                var allowed = missing.Count == 0;
                return new UdsPolicyDecision
                {
                    Allowed = allowed,
                    RequiresConfirmation = true,
                    Classification = classification,
                    Reason = allowed
                        ? "State-changing service approved (capability + policy + warning + confirmation)."
                        : $"State-changing service refused; missing: {string.Join(", ", missing)}.",
                    Missing = missing,
                };
            }
        }
    }

    private static bool Contains(IReadOnlyList<string> capabilities, string required)
    {
        foreach (var capability in capabilities)
        {
            if (string.Equals(capability, required, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
