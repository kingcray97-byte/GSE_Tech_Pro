using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Contracts;

// ADR-017: the one path on which a state-changing OEM request can reach a real bus. The app names an
// installed package record; the 32-bit host re-reads that record, checks every gate itself and builds the
// bytes. Rollout so far: ECU reset (0x11) from resets.json only. Routines (0x31), actuator tests (0x2F) and
// coding (0x2E) come in later phases and are refused.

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

    /// <summary>Package file the record is in; only <c>resets.json</c> is accepted so far.</summary>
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

    /// <summary>Id of the line in the host's audit record.</summary>
    public string AuditId { get; init; } = "";
    public bool IsSimulated { get; init; }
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
    public static readonly IReadOnlyList<string> SupportedCapabilities = new[] { "reset_services" };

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
    public bool Allowed => FailedCheck is null;
}

/// <summary>
/// Pure record checks of ADR-017 §2, shared by the host (which enforces them) and the app (which shows why an
/// entry is documentation only). Nothing missing is filled in (AGENTS.md rule 5).
/// </summary>
public static class DeviceWriteRules
{
    public const string ResetsSection = "resets.json";
    public const string ResetCapability = "reset_services";

    public static DeviceWritePlan ForReset(OemResetService reset, OemEcu? ecu, IReadOnlyList<string> packageCapabilities)
    {
        if (!string.Equals(reset.RequiredCapability, ResetCapability, StringComparison.Ordinal) ||
            !packageCapabilities.Contains(ResetCapability, StringComparer.Ordinal))
            return No(DeviceWriteChecks.Capability, "The package does not declare the reset capability.");

        if (reset.EmissionsRelated == true ||
            (reset.Description ?? "").Contains("emissions-related", StringComparison.OrdinalIgnoreCase))
            return No(DeviceWriteChecks.Emissions, "Emissions-related: documentation only, never run (ADR-017 section 6).");

        if (reset.RequiresSecurityAccess == true)
            return No(DeviceWriteChecks.SecurityAccess, "Needs security access (service $27), which the app does not provide.");

        switch (reset.Method)
        {
            case "ecu_reset":
                break;
            case "routine":
                return No(DeviceWriteChecks.Method, "Routine control ($31) is not enabled on real vehicles yet (ADR-017 phase B).");
            case "did_write":
                return No(DeviceWriteChecks.Method, "Writing data ($2E) is not enabled on real vehicles yet (ADR-017 phase C).");
            default:
                return No(DeviceWriteChecks.Method, "Manual procedure: follow the manufacturer's steps. Nothing is sent to the module.");
        }

        if (!IsTrusted(reset.Confidence))
            return No(DeviceWriteChecks.Confidence, "The reset data was not read from an OEM source or seen on a vehicle.");
        if (reset.ResetType is not { } type)
            return No(DeviceWriteChecks.Identifier, "The package has no reset type for this reset.");
        // 0x00 is reserved, and bit 7 would ask the ECU not to answer (ISO 14229-1).
        if (type is < 0x01 or > 0x7F)
            return No(DeviceWriteChecks.Identifier, $"Reset type {type} is outside $01-$7F.");
        // 0x02 is the programming session: flashing stays out of scope (ADR-017 §5).
        if (reset.Session is { } session && session is < 0x01 or > 0x7F or 0x02)
            return No(DeviceWriteChecks.Session, "The diagnostic session this reset asks for is not allowed.");
        if (reset.EngineState is { } state && !OemEngineStates.All.Contains(state, StringComparer.Ordinal))
            return No(DeviceWriteChecks.Package, $"Unknown engine state '{state}'.");
        if (reset.SafetyWarningRefs.Count == 0)
            return No(DeviceWriteChecks.SafetyWarning, "The reset has no safety warning.");
        if (AddressingProblem(ecu) is { } problem)
            return No(DeviceWriteChecks.Addressing, problem);

        return new DeviceWritePlan
        {
            Payload = new[] { UdsServices.EcuReset, (byte)type },
            Session = reset.Session is { } s ? (byte)s : null,
            EngineState = reset.EngineState ?? OemEngineStates.Off,
            Reason = string.Create(CultureInfo.InvariantCulture, $"Sends ECU reset $11 (type ${type:X2})."),
        };
    }

    /// <summary>True when an open channel talks to exactly this ECU.</summary>
    public static bool ChannelMatches(DiagnosticChannelAddressing channel, OemEcu ecu) =>
        channel.Protocol == ProtocolType.UDS &&
        channel.RequestId is not null && channel.RequestId == ecu.RequestId &&
        channel.ResponseId is not null && channel.ResponseId == ecu.ResponseId &&
        channel.IsExtended == ecu.IsExtended;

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
