using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Contracts;

// ADR-017: the one path on which a state-changing OEM request can reach a real bus. The app names an
// installed package record; the 32-bit host re-reads that record, checks every gate itself and builds the
// bytes. Rollout so far: ECU reset (0x11) and routine resets (0x31) from resets.json, and actuator tests (0x2F, 0x31)
// from actuators.json. Coding (0x2E) comes in a later phase and is refused.

/// <summary>Names of the host's checks, returned in <see cref="HostError.Detail"/> with <see cref="HostErrorCodes.PolicyRefused"/>.</summary>
public static class DeviceWriteChecks
{
    public const string AdminPolicy = "admin_policy";
    public const string Package = "package";
    public const string Capability = "capability";
    public const string SafetyWarning = "safety_warning";
    public const string Confidence = "confidence";
    public const string Emissions = "emissions";
    public const string SecurityAccess = "security_access";
    public const string Method = "method";
    public const string Identifier = "identifier";
    public const string Session = "session";
    public const string Addressing = "addressing";
    public const string Channel = "channel";
    public const string Duration = "duration";
    public const string Payload = "payload";
    public const string Approval = "approval";
    public const string Audit = "audit";
}

/// <summary>Engine states a write record may require (<see cref="OemResetService.EngineState"/>).</summary>
public static class OemEngineStates
{
    public const string Off = "off";
    public const string Running = "running";
    public const string Either = "either";

    /// <summary>Every allowed value.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Off, Running, Either };
}

/// <summary>Points at one record of one exact installed package.</summary>
public sealed record OemRecordRef
{
    public string PackageId { get; init; } = "";
    public string Version { get; init; } = "";

    /// <summary>SHA-256 (hex) of the package's <c>manifest.json</c>, which itself lists the hash of every file.</summary>
    public string ManifestSha256 { get; init; } = "";

    /// <summary>Package file the record is in: <c>resets.json</c> or <c>actuators.json</c>.</summary>
    public string Section { get; init; } = "";

    public string RecordId { get; init; } = "";
}

/// <summary>A fresh, single-use approval for one exact payload (ADR-017 §2.5).</summary>
public sealed record WriteApproval
{
    /// <summary>Longest validity the host accepts.</summary>
    public const int MaxValiditySeconds = 30;

    public string Nonce { get; init; } = "";

    /// <summary>End of validity, at most <see cref="MaxValiditySeconds"/> from now.</summary>
    public DateTimeOffset ExpiresUtc { get; init; }

    public string TechnicianId { get; init; } = "";

    /// <summary>SHA-256 (hex) of the payload the technician saw.</summary>
    public string PayloadSha256 { get; init; } = "";

    /// <summary>The record the technician saw.</summary>
    public OemRecordRef Record { get; init; } = new();

    /// <summary>Ids of the checklist items the technician ticked (<see cref="WriteChecklistItem.Id"/>).</summary>
    public IReadOnlyList<string> PreconditionsAcknowledged { get; init; } = Array.Empty<string>();
}

/// <summary>Parameters for <c>prepare-write</c>: run every check that needs no approval, and send nothing that changes state.</summary>
public sealed record PrepareWriteParams
{
    public string ChannelId { get; init; } = "";
    public OemRecordRef Record { get; init; } = new();
}

/// <summary>One thing the technician must confirm because the host could not read it on the bus.</summary>
public sealed record WriteChecklistItem
{
    public string Id { get; init; } = "";
    public string Text { get; init; } = "";
}

/// <summary>What the technician is asked to approve.</summary>
public sealed record PrepareWriteResult
{
    public string RecordName { get; init; } = "";

    /// <summary>The exact request, built by the host from the package record.</summary>
    public string PayloadBase64 { get; init; } = "";

    /// <summary>Full text of the record's safety warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public IReadOnlyList<WriteChecklistItem> Checklist { get; init; } = Array.Empty<WriteChecklistItem>();

    /// <summary>Vehicle state the host read on the bus (engine speed, vehicle speed).</summary>
    public IReadOnlyList<PidValue> Readings { get; init; } = Array.Empty<PidValue>();

    /// <summary>For a function that keeps running: the host ends it after this many seconds. Null when there is nothing to end.</summary>
    public int? MaxDurationSeconds { get; init; }

    public string? Vin { get; init; }
    public bool IsSimulated { get; init; }
}

/// <summary>Parameters for <c>send-write</c>.</summary>
public sealed record SendWriteParams
{
    public string ChannelId { get; init; } = "";
    public OemRecordRef Record { get; init; } = new();
    public string PayloadBase64 { get; init; } = "";
    public WriteApproval? Approval { get; init; }
}

/// <summary>Values of <see cref="SendWriteResult.Outcome"/>.</summary>
public static class WriteOutcomes
{
    /// <summary>The ECU answered positively.</summary>
    public const string Accepted = "accepted";

    /// <summary>The ECU answered with a negative response; see <see cref="SendWriteResult.Negative"/>.</summary>
    public const string Refused = "refused";

    /// <summary>The request was sent and no valid answer came: whether the ECU acted on it is unknown.</summary>
    public const string NoAnswer = "no_answer";
}

/// <summary>Outcome of one <c>send-write</c> that passed every check.</summary>
public sealed record SendWriteResult
{
    public string Outcome { get; init; } = WriteOutcomes.NoAnswer;
    public string? DataBase64 { get; init; }
    public DiagnosticNegativeResponse? Negative { get; init; }

    /// <summary>After a reset: true when the ECU answered again, false when it did not in time, null when not checked.</summary>
    public bool? EcuAnsweredAfterwards { get; init; }

    /// <summary>
    /// Set when the function keeps running: pass it to <c>write-status</c> and <c>stop-write</c>. The host ends the run
    /// itself at the time limit, when the module stops answering, and when the app or the connection goes away.
    /// </summary>
    public string? RunId { get; init; }

    /// <summary>
    /// How the stop request went when the host had to end the function at once, because the start got no valid answer.
    /// </summary>
    public WriteRunEnd? End { get; init; }

    /// <summary>Id of the line in the host's audit record.</summary>
    public string AuditId { get; init; } = "";
    public bool IsSimulated { get; init; }
}

/// <summary>Why a run ended (<see cref="WriteRunEnd.Reason"/>).</summary>
public static class WriteEndReasons
{
    public const string Technician = "technician";
    public const string TimeLimit = "time_limit";

    /// <summary>The module stopped answering while the function ran.</summary>
    public const string NoContact = "no_contact";

    /// <summary>The app, the pipe or the vehicle connection went away.</summary>
    public const string Disconnected = "disconnected";

    /// <summary>The start request got no valid answer, so the host sent the stop request to be safe.</summary>
    public const string StartUncertain = "start_uncertain";
}

/// <summary>How a run ended: why, and what the module said to the stop request.</summary>
public sealed record WriteRunEnd
{
    public string Reason { get; init; } = "";

    /// <summary>A <see cref="WriteOutcomes"/> value for the stop request. Only "accepted" means the module confirmed it.</summary>
    public string Outcome { get; init; } = WriteOutcomes.NoAnswer;
    public string? DataBase64 { get; init; }
    public DiagnosticNegativeResponse? Negative { get; init; }
}

/// <summary>Parameters for <c>write-status</c> and <c>stop-write</c>.</summary>
public sealed record WriteRunParams
{
    public string RunId { get; init; } = "";
}

/// <summary>Result of <c>write-status</c> and <c>stop-write</c>. <see cref="End"/> is null while the function runs.</summary>
public sealed record WriteRunStatus
{
    public int SecondsLeft { get; init; }
    public WriteRunEnd? End { get; init; }
}

/// <summary>One package an administrator allowed, bound to its exact contents.</summary>
public sealed record DeviceWritePolicyEntry
{
    public string PackageId { get; init; } = "";
    public string Version { get; init; } = "";
    public string ManifestSha256 { get; init; } = "";
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public string? ApprovedBy { get; init; }
    public DateTimeOffset? ApprovedUtc { get; init; }
}

/// <summary>
/// The administrator policy (<c>%ProgramData%\GseTechPro\policy\device-writes.json</c>). No file means no writes.
/// An entry names the exact package contents, so an updated or altered package needs a new approval.
/// </summary>
public sealed record DeviceWritePolicy
{
    public int FormatVersion { get; init; } = 1;
    public IReadOnlyList<DeviceWritePolicyEntry> Packages { get; init; } = Array.Empty<DeviceWritePolicyEntry>();

    /// <summary>Capabilities an administrator can turn on in this version (ADR-017 rollout).</summary>
    public static readonly IReadOnlyList<string> SupportedCapabilities = new[] { "reset_services", "actuator_test" };

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GseTechPro", "policy", "device-writes.json");

    /// <summary>True when the policy allows <paramref name="capability"/> for exactly this package content.</summary>
    public bool Allows(OemRecordRef record, string capability) =>
        FormatVersion == 1 && SupportedCapabilities.Contains(capability, StringComparer.Ordinal) && Packages.Any(p =>
            string.Equals(p.PackageId, record.PackageId, StringComparison.Ordinal) &&
            string.Equals(p.Version, record.Version, StringComparison.Ordinal) &&
            string.Equals(p.ManifestSha256, record.ManifestSha256, StringComparison.OrdinalIgnoreCase) &&
            p.Capabilities.Contains(capability, StringComparer.Ordinal));
}

/// <summary>Whether a record may be executed, and the bytes it describes.</summary>
public sealed record DeviceWritePlan
{
    /// <summary>One of <see cref="DeviceWriteChecks"/>, or null when every record check passed.</summary>
    public string? FailedCheck { get; init; }
    public string Reason { get; init; } = "";
    public byte[] Payload { get; init; } = Array.Empty<byte>();
    public byte? Session { get; init; }
    public string EngineState { get; init; } = OemEngineStates.Off;

    /// <summary>Request that ends the function (return control / stop routine); null when there is nothing to end.</summary>
    public byte[]? Stop { get; init; }

    /// <summary>Time limit for a function with a <see cref="Stop"/> request.</summary>
    public int? MaxDurationSeconds { get; init; }
    public bool Allowed => FailedCheck is null;
}

/// <summary>
/// Pure record checks of ADR-017 §2, shared by the host (which enforces them) and the app (which shows why an
/// entry is documentation only). Nothing missing is filled in (AGENTS.md rule 5).
/// </summary>
public static class DeviceWriteRules
{
    public const string ResetsSection = "resets.json";
    public const string ActuatorsSection = "actuators.json";
    public const string ResetCapability = "reset_services";
    public const string ActuatorCapability = "actuator_test";

    /// <summary>Capability an administrator must allow for a package section; null for a section that can never run.</summary>
    public static string? CapabilityOf(string section) => section switch
    {
        ResetsSection => ResetCapability,
        ActuatorsSection => ActuatorCapability,
        _ => null,
    };

    public static DeviceWritePlan ForReset(OemResetService reset, OemEcu? ecu, IReadOnlyList<string> packageCapabilities)
    {
        if (CommonProblem(new Gates(ResetCapability, reset.RequiredCapability, packageCapabilities, reset.EmissionsRelated,
                reset.Description, reset.RequiresSecurityAccess, reset.Confidence, reset.Session, reset.EngineState,
                reset.SafetyWarningRefs)) is { } problem)
            return problem;

        byte[] payload;
        byte[]? stop = null;
        string text;
        switch (reset.Method)
        {
            case "ecu_reset":
                if (reset.ResetType is not { } type)
                    return No(DeviceWriteChecks.Identifier, "The package has no reset type for this reset.");
                // 0x00 is reserved, and bit 7 would ask the ECU not to answer (ISO 14229-1).
                if (type is < 0x01 or > 0x7F)
                    return No(DeviceWriteChecks.Identifier, $"Reset type {type} is outside $01-$7F.");
                payload = new[] { UdsServices.EcuReset, (byte)type };
                text = string.Create(CultureInfo.InvariantCulture, $"Sends ECU reset $11 (type ${type:X2}).");
                break;

            case "routine":
                if (reset.RoutineId is not (>= 0 and <= 0xFFFF))
                    return No(DeviceWriteChecks.Identifier, "The package has no routine id for this reset.");
                // A regeneration heats the aftertreatment system, so it counts as emissions-related until a person has
                // reviewed the record and set emissions_related to false (ADR-017 §6).
                if (reset.Purpose == "regeneration" && reset.EmissionsRelated != false)
                    return No(DeviceWriteChecks.Emissions, "A regeneration counts as emissions-related until the package says otherwise (ADR-017 section 6).");
                // The ECU drops any other session after a few seconds without requests, which ends the routine. Keeping
                // it open needs a limit from the package.
                if (reset.Session is not (null or 1) && reset.MaxDurationSeconds is null)
                    return No(DeviceWriteChecks.Duration, "The routine needs a diagnostic session kept open, and the package gives no time limit.");
                payload = Routine(0x01, reset.RoutineId.Value);
                if (reset.MaxDurationSeconds is not null)
                    stop = Routine(0x02, reset.RoutineId.Value);
                text = string.Create(CultureInfo.InvariantCulture, $"Sends routine control $31 (start) for routine ${reset.RoutineId:X4}.");
                break;

            case "did_write":
                return No(DeviceWriteChecks.Method, "Writing data ($2E) is not enabled on real vehicles yet (ADR-017 phase C).");
            default:
                return No(DeviceWriteChecks.Method, "Manual procedure: follow the manufacturer's steps. Nothing is sent to the module.");
        }

        return Finish(payload, stop, reset.MaxDurationSeconds, reset.Session, reset.EngineState, text, ecu);
    }

    public static DeviceWritePlan ForActuator(OemActuatorTest test, OemEcu? ecu, IReadOnlyList<string> packageCapabilities)
    {
        if (CommonProblem(new Gates(ActuatorCapability, test.RequiredCapability, packageCapabilities, test.EmissionsRelated,
                test.Description, test.RequiresSecurityAccess, test.Confidence, test.Session, test.EngineState,
                test.SafetyWarningRefs)) is { } problem)
            return problem;
        if (test.MaxDurationSeconds is null)
            return No(DeviceWriteChecks.Duration, "The package gives no time limit for this test, so it stays documentation only.");

        byte[] payload;
        byte[] stop;
        string text;
        switch (test.Method)
        {
            case "io_control":
                if (test.Did is not (>= 0 and <= 0xFFFF))
                    return No(DeviceWriteChecks.Identifier, "The package has no DID for this test.");
                if (StartOption(test.ControlOptions) is not { } option)
                    return No(DeviceWriteChecks.Identifier, "The package has no control option that starts this test.");
                byte[] state = Array.Empty<byte>();
                if (option == 0x03)
                {
                    if (test.Parameters.Count == 0)
                        return No(DeviceWriteChecks.Identifier, "The package does not say which state to set.");
                    if (OemParameterEncoder.Encode(test.Parameters, out var why) is not { } encoded)
                        return No(DeviceWriteChecks.Identifier, why!);
                    state = encoded;
                }

                payload = new byte[] { UdsServices.InputOutputControlByIdentifier, Hi(test.Did.Value), Lo(test.Did.Value), option }.Concat(state).ToArray();
                stop = new byte[] { UdsServices.InputOutputControlByIdentifier, Hi(test.Did.Value), Lo(test.Did.Value), 0x00 };
                text = string.Create(CultureInfo.InvariantCulture, $"Sends I/O control $2F for DID ${test.Did:X4}.");
                break;

            case "routine":
                if (test.RoutineId is not (>= 0 and <= 0xFFFF))
                    return No(DeviceWriteChecks.Identifier, "The package has no routine id for this test.");
                if (OemParameterEncoder.Encode(test.Parameters, out var missing) is not { } options)
                    return No(DeviceWriteChecks.Identifier, missing!);
                payload = Routine(0x01, test.RoutineId.Value).Concat(options).ToArray();
                stop = Routine(0x02, test.RoutineId.Value);
                text = string.Create(CultureInfo.InvariantCulture, $"Sends routine control $31 (start) for routine ${test.RoutineId:X4}.");
                break;

            default:
                return No(DeviceWriteChecks.Method, $"Unknown test method '{test.Method}'.");
        }

        return Finish(payload, stop, test.MaxDurationSeconds, test.Session, test.EngineState, text, ecu);
    }

    /// <summary>The first listed I/O control option that does something; "return control" only ends a test.</summary>
    public static byte? StartOption(IReadOnlyList<string> options) => options.Select<string, byte?>(o => o switch
    {
        "reset_to_default" => 0x01,
        "freeze_current_state" => 0x02,
        "short_term_adjustment" => 0x03,
        _ => null,
    }).FirstOrDefault(o => o is not null);

    /// <summary>True when an open channel talks to exactly this ECU.</summary>
    public static bool ChannelMatches(DiagnosticChannelAddressing channel, OemEcu ecu) =>
        channel.Protocol == ProtocolType.UDS &&
        channel.RequestId is not null && channel.RequestId == ecu.RequestId &&
        channel.ResponseId is not null && channel.ResponseId == ecu.ResponseId &&
        channel.IsExtended == ecu.IsExtended;

    private sealed record Gates(
        string Capability, string RequiredCapability, IReadOnlyList<string> PackageCapabilities, bool? EmissionsRelated,
        string? Description, bool? RequiresSecurityAccess, string Confidence, int? Session, string? EngineState,
        IReadOnlyList<string> SafetyWarningRefs);

    /// <summary>The checks every kind of record shares.</summary>
    private static DeviceWritePlan? CommonProblem(Gates g)
    {
        if (!string.Equals(g.RequiredCapability, g.Capability, StringComparison.Ordinal) ||
            !g.PackageCapabilities.Contains(g.Capability, StringComparer.Ordinal))
            return No(DeviceWriteChecks.Capability, $"The package does not declare the capability this needs ({g.Capability}).");
        if (g.EmissionsRelated == true || (g.Description ?? "").Contains("emissions-related", StringComparison.OrdinalIgnoreCase))
            return No(DeviceWriteChecks.Emissions, "Emissions-related: documentation only, never run (ADR-017 section 6).");
        if (g.RequiresSecurityAccess == true)
            return No(DeviceWriteChecks.SecurityAccess, "Needs security access (service $27), which the app does not provide.");
        if (!IsTrusted(g.Confidence))
            return No(DeviceWriteChecks.Confidence, "The data was not read from an OEM source or seen on a vehicle.");
        // 0x02 is the programming session: flashing stays out of scope (ADR-017 §5).
        if (g.Session is < 0x01 or > 0x7F or 0x02)
            return No(DeviceWriteChecks.Session, "The diagnostic session this asks for is not allowed.");
        if (g.EngineState is { } state && !OemEngineStates.All.Contains(state, StringComparer.Ordinal))
            return No(DeviceWriteChecks.Package, $"Unknown engine state '{state}'.");
        return g.SafetyWarningRefs.Count == 0 ? No(DeviceWriteChecks.SafetyWarning, "The package gives no safety warning for this.") : null;
    }

    private static DeviceWritePlan Finish(
        byte[] payload, byte[]? stop, int? maxDuration, int? session, string? engineState, string text, OemEcu? ecu)
    {
        if (stop is not null && maxDuration is not > 0)
            return No(DeviceWriteChecks.Duration, "The time limit in the package is not valid.");
        if (AddressingProblem(ecu) is { } problem)
            return No(DeviceWriteChecks.Addressing, problem);
        return new DeviceWritePlan
        {
            Payload = payload,
            Stop = stop,
            MaxDurationSeconds = stop is null ? null : maxDuration,
            Session = session is { } s ? (byte)s : null,
            EngineState = engineState ?? OemEngineStates.Off,
            Reason = stop is null ? text : string.Create(CultureInfo.InvariantCulture, $"{text} It is stopped after {maxDuration} s at the latest."),
        };
    }

    private static byte[] Routine(byte subFunction, int id) => new byte[] { UdsServices.RoutineControl, subFunction, Hi(id), Lo(id) };
    private static byte Hi(int value) => (byte)(value >> 8);
    private static byte Lo(int value) => (byte)value;

    private static string? AddressingProblem(OemEcu? ecu)
    {
        if (ecu is null)
            return "The module is not listed in the package.";
        if (ecu.RequestId is not { } request || ecu.ResponseId is not { } response)
            return "The package has no CAN addressing for this module.";
        if (!IsTrusted(ecu.AddressingConfidence))
            return "The module's CAN addressing was not read from an OEM source or seen on a vehicle.";
        var max = ecu.IsExtended ? 0x1FFFFFFFu : 0x7FFu;
        if (request > max || response > max || request == response)
            return "The module's CAN addressing is not valid.";
        // Functional (broadcast) requests would reset every module on the bus.
        if (!ecu.IsExtended && request == 0x7DF || ecu.IsExtended && (request & 0x00FF0000) == 0x00DB0000)
            return "The module's CAN address is a broadcast address.";
        return null;
    }

    private static bool IsTrusted(string? confidence) => confidence is OemConfidence.Source or OemConfidence.Observed;

    private static DeviceWritePlan No(string check, string reason) => new() { FailedCheck = check, Reason = reason };
}
