using System.Text.Json;
using System.Text.Json.Serialization;
using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Contracts;

/// <summary>
/// The <c>manifest.json</c> of an OEM data package (`.gseoem`, ADR-015). It is declarative metadata:
/// identity, SemVer, the engine-API range it was authored against, the quality tier, match rules,
/// priority, declared capabilities, and a per-file SHA-256 + size for every file in the zip. Packages
/// contain no code; capabilities only ever <em>request</em> engine features.
/// <para>Fields the source data does not provide are <c>null</c> / empty — never invented
/// (AGENTS.md rule 5).</para>
/// </summary>
public sealed record OemPackageManifest
{
    /// <summary>Schema version of the package format (independent of <see cref="Version"/>).</summary>
    public int FormatVersion { get; init; } = 1;

    /// <summary>Stable package id, e.g. "allison.gen3". Unique across installed packages.</summary>
    public string Id { get; init; } = "";

    /// <summary>Human-readable name, e.g. "Allison Gen 3".</summary>
    public string Name { get; init; } = "";

    /// <summary>Package version (SemVer), e.g. "0.1.0".</summary>
    public SemanticVersion Version { get; init; }

    /// <summary>Lowest engine-API version this package is valid for (inclusive).</summary>
    public SemanticVersion EngineApiMin { get; init; }

    /// <summary>Highest engine-API version this package is valid for (inclusive).</summary>
    public SemanticVersion EngineApiMax { get; init; }

    /// <summary>Quality tier (0–3), see <see cref="OemPackageTier"/> / <see cref="OemTiers"/>.</summary>
    public int Tier { get; init; }

    /// <summary>Match rules that decide whether this package applies to a vehicle profile.</summary>
    public OemMatchRules Match { get; init; } = new();

    /// <summary>Resolution priority; higher wins. Ties break on version, then registration order.</summary>
    public int Priority { get; init; }

    /// <summary>
    /// Declared capabilities, e.g. "read_dtc", "clear_dtc", "live_data", "procedures". A state-changing
    /// service requires a matching capability here (see <see cref="UdsPolicy"/>).
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();

    /// <summary>Every file in the package (relative path, forward slashes) with its SHA-256 and size.</summary>
    public IReadOnlyList<OemFileEntry> Files { get; init; } = Array.Empty<OemFileEntry>();

    /// <summary>Where this data came from (manual/standard citation), or null when unrecorded.</summary>
    public string? Source { get; init; }

    /// <summary>Free-form note on what is covered vs still <c>TODO: needs spec from manual</c>.</summary>
    public string? CoverageNote { get; init; }

    /// <summary>Convenience: <see cref="EngineApiMin"/>..<see cref="EngineApiMax"/> as a range.</summary>
    [JsonIgnore]
    public EngineApiRange EngineApi => new(EngineApiMin, EngineApiMax);
}

/// <summary>
/// How a package is matched to a <see cref="VehicleProfile"/> (ADR-015). An empty list means "any" for
/// that dimension, so a package with all-empty rules matches every profile (use with care; priority
/// orders it).
/// </summary>
public sealed record OemMatchRules
{
    /// <summary>Makes matched case-insensitively; empty = any make.</summary>
    public IReadOnlyList<string> Makes { get; init; } = Array.Empty<string>();

    /// <summary>Inclusive lower model-year bound; null = open.</summary>
    public int? YearMin { get; init; }

    /// <summary>Inclusive upper model-year bound; null = open.</summary>
    public int? YearMax { get; init; }

    /// <summary>Regions matched; empty = any region.</summary>
    public IReadOnlyList<VehicleRegion> Regions { get; init; } = Array.Empty<VehicleRegion>();

    /// <summary>Protocols matched; empty = any protocol.</summary>
    public IReadOnlyList<ProtocolType> Protocols { get; init; } = Array.Empty<ProtocolType>();

    /// <summary>ECU ids matched against <see cref="VehicleInfo"/> <c>Ecus</c>; empty = any ECU.</summary>
    public IReadOnlyList<string> EcuIds { get; init; } = Array.Empty<string>();
}

/// <summary>One file in a package with its SHA-256 (lowercase hex) and byte size.</summary>
public sealed record OemFileEntry
{
    /// <summary>Relative path inside the zip, forward slashes, e.g. "dtcs.json".</summary>
    public string Path { get; init; } = "";

    /// <summary>SHA-256 digest, lowercase hex (64 chars).</summary>
    public string Sha256 { get; init; } = "";

    /// <summary>Uncompressed size in bytes.</summary>
    public long SizeBytes { get; init; }
}

/// <summary>One ECU/controller a package knows about (<c>ecus.json</c>). Addressing is nullable.</summary>
public sealed record OemEcu
{
    /// <summary>Stable ECU id within the package; matched by <see cref="OemMatchRules.EcuIds"/>.</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name; null when unknown.</summary>
    public string? Name { get; init; }

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>CAN identifier to send a physical request to (UDS); null when unknown (tier &lt; 2).</summary>
    public uint? RequestId { get; init; }

    /// <summary>CAN identifier the ECU responds on; null = derive from <see cref="RequestId"/>.</summary>
    public uint? ResponseId { get; init; }

    /// <summary>True when the CAN ids are 29-bit (J1939); false for 11-bit.</summary>
    public bool IsExtended { get; init; }

    /// <summary>J1939 destination address; null when unknown.</summary>
    public byte? TargetAddress { get; init; }

    /// <summary>J1939 source address; null when unknown.</summary>
    public byte? SourceAddress { get; init; }

    /// <summary>Protocols this ECU speaks; empty when unknown.</summary>
    public IReadOnlyList<ProtocolType> Protocols { get; init; } = Array.Empty<ProtocolType>();

    /// <summary>
    /// How <see cref="RequestId"/>/<see cref="ResponseId"/> were obtained (<see cref="OemConfidence"/>); null = not
    /// checked. Writes to real hardware need "source" or "observed" (ADR-017 §2.4).
    /// </summary>
    public string? AddressingConfidence { get; init; }

    /// <summary>Citation (manual/standard), or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>
/// One DTC a package describes (<c>dtcs.json</c>). Identity is (<see cref="OemPackageManifest.Id"/>,
/// <see cref="DisplayCode"/>) — never the numeric code, which OEMs reuse (ADR-015 §6).
/// </summary>
public sealed record OemDtc
{
    /// <summary>Display code unique within the package, e.g. "P0700" or an OEM code.</summary>
    public string DisplayCode { get; init; } = "";

    /// <summary>Numeric trouble code (may be shared with other DTCs/packages); null when unknown. Not a key.</summary>
    public string? NumericCode { get; init; }

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>System, e.g. "transmission"; null when unknown.</summary>
    public string? System { get; init; }

    /// <summary>Severity; null when unknown.</summary>
    public string? Severity { get; init; }

    /// <summary>SPN (J1939); null when not applicable/unknown.</summary>
    public int? Spn { get; init; }

    /// <summary>FMI (J1939); null when not applicable/unknown.</summary>
    public int? Fmi { get; init; }

    /// <summary>Protocol this code belongs to; null when unknown.</summary>
    public ProtocolType? Protocol { get; init; }

    /// <summary>Citation (manual/standard), or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>Declarative scaling kinds for <see cref="OemPid.ScalingKind"/> (string constants, not an enum).</summary>
public static class OemPidScaling
{
    /// <summary>Linear: <c>raw * scale + offset</c>.</summary>
    public const string Linear = "linear";

    /// <summary>Enumeration table: raw integer → named value.</summary>
    public const string Enumeration = "enumeration";

    /// <summary>Bitfield: each bit is an independent named flag.</summary>
    public const string Bitfield = "bitfield";

    /// <summary>String (raw bytes/characters are the value).</summary>
    public const string String = "string";
}

/// <summary>
/// One live-data parameter a package describes (<c>pids.json</c>). Scaling is fully declarative and
/// nullable: <see cref="Scale"/>/<see cref="Offset"/> for <see cref="OemPidScaling.Linear"/>,
/// <see cref="EnumValues"/> for <see cref="OemPidScaling.Enumeration"/>, <see cref="Bits"/> for
/// <see cref="OemPidScaling.Bitfield"/>. Unknowns stay null (rule 5).
/// </summary>
public sealed record OemPid
{
    /// <summary>Stable PID id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name; null when unknown.</summary>
    public string? Name { get; init; }

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>Display unit (e.g. "kPa", "V"); null when unknown. Consumers canonicalize before display.</summary>
    public string? Unit { get; init; }

    /// <summary>Scaling kind, one of <see cref="OemPidScaling"/>. Defaults to <see cref="OemPidScaling.Linear"/>.</summary>
    public string ScalingKind { get; init; } = OemPidScaling.Linear;

    /// <summary>Linear multiplier; null when not linear or unknown.</summary>
    public double? Scale { get; init; }

    /// <summary>Linear offset; null when not linear or unknown.</summary>
    public double? Offset { get; init; }

    /// <summary>Enumeration table (raw value → name); empty when not <see cref="OemPidScaling.Enumeration"/>.</summary>
    public IReadOnlyList<OemPidEnumValue> EnumValues { get; init; } = Array.Empty<OemPidEnumValue>();

    /// <summary>Bitfield definitions; empty when not <see cref="OemPidScaling.Bitfield"/>.</summary>
    public IReadOnlyList<OemPidBit> Bits { get; init; } = Array.Empty<OemPidBit>();

    /// <summary>Citation (manual/standard), or null when unrecorded.</summary>
    public string? Source { get; init; }

    // Request and position (format 2, ADR-015 §11). All optional; null = not given by the source.

    /// <summary>ECU id from <c>ecus.json</c> that answers this PID; null when unknown.</summary>
    public string? EcuId { get; init; }

    /// <summary>Request service id (0x01 OBD mode 1, 0x22 ReadDataByIdentifier, 0x21 by local id, …); null when unknown.</summary>
    public int? Service { get; init; }

    /// <summary>PID / DID / local identifier sent after the service id; null when unknown.</summary>
    public int? Identifier { get; init; }

    /// <summary>Zero-based index of the first value byte in the response data after the echoed identifier; null when unknown.</summary>
    public int? ByteOffset { get; init; }

    /// <summary>Bit offset inside the first byte (0 = least significant); null = 0.</summary>
    public int? BitOffset { get; init; }

    /// <summary>Raw value width in bits (1-64); null when unknown.</summary>
    public int? BitLength { get; init; }

    /// <summary>True when the raw value is two's complement; null when unknown.</summary>
    public bool? IsSigned { get; init; }

    /// <summary>One of <see cref="OemByteOrders"/>; null = big endian (diagnostic responses).</summary>
    public string? ByteOrder { get; init; }
}

/// <summary>A raw integer → display name mapping in an <see cref="OemPid"/> enumeration table.</summary>
public sealed record OemPidEnumValue
{
    /// <summary>Raw integer value.</summary>
    public int Value { get; init; }

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";
}

/// <summary>One bit in an <see cref="OemPid"/> bitfield.</summary>
public sealed record OemPidBit
{
    /// <summary>Zero-based bit index.</summary>
    public int Bit { get; init; }

    /// <summary>Meaning of the bit when set.</summary>
    public string Name { get; init; } = "";
}

/// <summary>
/// A diagnostic service/actuation template (<c>services.json</c>). It names an engine-known service id
/// (see <see cref="UdsServices"/>) and a declarative parameter template; it never defines a new bus
/// operation. <see cref="IsStateChanging"/> marks services that require the safety gate.
/// </summary>
public sealed record OemServiceTemplate
{
    /// <summary>Stable template id within the package.</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>Engine-known service id, e.g. "uds.0x22" (see <see cref="UdsServices"/>).</summary>
    public string ServiceId { get; init; } = "";

    /// <summary>True when this service changes vehicle state (requires the gate); false = read-only.</summary>
    public bool IsStateChanging { get; init; }

    /// <summary>Capability the manifest must declare for a state-changing service; null for read-only.</summary>
    public string? RequiredCapability { get; init; }

    /// <summary>Safety-warning references shown before a state-changing request.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    /// <summary>Declarative parameters templated over the engine-known request shape.</summary>
    public IReadOnlyList<OemServiceParameter> Parameters { get; init; } = Array.Empty<OemServiceParameter>();

    /// <summary>Citation (manual/standard), or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>One parameter of an <see cref="OemServiceTemplate"/>, typed declaratively.</summary>
public sealed record OemServiceParameter
{
    /// <summary>Parameter name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>Declarative type: "byte", "uint16", "uint32", "bytes", "enum" or "string".</summary>
    public string Type { get; init; } = "byte";

    /// <summary>Default value as text; null when the technician must supply it.</summary>
    public string? Default { get; init; }

    /// <summary>Allowed choices for an "enum" parameter; empty otherwise.</summary>
    public IReadOnlyList<OemPidEnumValue> Choices { get; init; } = Array.Empty<OemPidEnumValue>();
}

/// <summary>A manufacturer procedure (<c>procedures/&lt;id&gt;.json</c>), with safety references.</summary>
public sealed record OemProcedure
{
    /// <summary>Stable procedure id (matches its file name).</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Description; null when unknown.</summary>
    public string? Description { get; init; }

    /// <summary>System, e.g. "transmission"; null when unknown.</summary>
    public string? System { get; init; }

    /// <summary>Ordered instructions. Unknown details are <c>TODO: needs spec from manual</c>, never invented.</summary>
    public IReadOnlyList<string> Steps { get; init; } = Array.Empty<string>();

    /// <summary>Safety-warning references shown before the procedure.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    /// <summary>Citation (manual/standard + page), or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>A vehicle the package covers (<c>vehicles.json</c>); merged into the vehicle catalog.</summary>
public sealed record OemVehicleEntry
{
    /// <summary>Model year; null when unknown.</summary>
    public int? Year { get; init; }

    /// <summary>Make (e.g. "Freightliner").</summary>
    public string Make { get; init; } = "";

    /// <summary>Model (e.g. "Cascadia").</summary>
    public string Model { get; init; } = "";

    /// <summary>Market region.</summary>
    public VehicleRegion Region { get; init; }

    /// <summary>Engine; null when unknown.</summary>
    public string? Engine { get; init; }

    /// <summary>ECU ids from <see cref="OemEcu"/> this vehicle carries; empty when unknown.</summary>
    public IReadOnlyList<string> EcuIds { get; init; } = Array.Empty<string>();

    /// <summary>Citation, or null when unrecorded.</summary>
    public string? Source { get; init; }
}

/// <summary>Summary of an installed package returned by <see cref="Abstractions.IOemPackageStore.List"/>.</summary>
public sealed record OemPackageInfo
{
    /// <summary>Stable package id (matches <see cref="OemPackageManifest.Id"/>).</summary>
    public string Id { get; init; } = "";

    /// <summary>Display name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Installed version.</summary>
    public SemanticVersion Version { get; init; }

    /// <summary>Quality tier (0–3).</summary>
    public int Tier { get; init; }

    /// <summary>Absolute install directory (<c>%ProgramData%\GseTechPro\oem\&lt;id&gt;\&lt;version&gt;</c>).</summary>
    public string InstallPath { get; init; } = "";

    /// <summary>True when this version is the active one (only one version is active per id).</summary>
    public bool IsActive { get; init; } = true;

    /// <summary>The previous version kept for rollback (SemVer string), or null when none.</summary>
    public string? PreviousVersion { get; init; }
}

/// <summary>Raised when the set of installed packages changes (install/remove/rollback/reload).</summary>
public sealed class OemPackagesChangedEventArgs : EventArgs
{
    /// <summary>The package id that changed, or null when the change is store-wide.</summary>
    public string? PackageId { get; init; }

    /// <summary>Human-readable reason, e.g. "installed", "removed", "rolled back", "reloaded".</summary>
    public string Reason { get; init; } = "";
}

/// <summary>Result of <see cref="Abstractions.IOemPackageLoader.Validate"/>.</summary>
public sealed record OemPackageValidationResult
{
    /// <summary>True when the package is structurally sound and its hashes verify.</summary>
    public bool IsValid { get; init; }

    /// <summary>Human-readable validation errors (empty when valid).</summary>
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    /// <summary>The parsed manifest, or null when the manifest itself failed to parse.</summary>
    public OemPackageManifest? Manifest { get; init; }
}

/// <summary>A validated, opened package (manifest + parsed content) returned by <see cref="Abstractions.IOemPackageLoader.Open"/>.</summary>
public sealed record OemLoadedPackage
{
    /// <summary>The package manifest.</summary>
    public OemPackageManifest Manifest { get; init; } = new();

    /// <summary>Absolute root (unpacked directory) the content was read from.</summary>
    public string RootPath { get; init; } = "";

    /// <summary>Parsed ECUs.</summary>
    public IReadOnlyList<OemEcu> Ecus { get; init; } = Array.Empty<OemEcu>();

    /// <summary>Parsed DTCs.</summary>
    public IReadOnlyList<OemDtc> Dtcs { get; init; } = Array.Empty<OemDtc>();

    /// <summary>Parsed PIDs.</summary>
    public IReadOnlyList<OemPid> Pids { get; init; } = Array.Empty<OemPid>();

    /// <summary>Parsed service templates.</summary>
    public IReadOnlyList<OemServiceTemplate> Services { get; init; } = Array.Empty<OemServiceTemplate>();

    /// <summary>Parsed procedures.</summary>
    public IReadOnlyList<OemProcedure> Procedures { get; init; } = Array.Empty<OemProcedure>();

    /// <summary>Parsed vehicle entries.</summary>
    public IReadOnlyList<OemVehicleEntry> Vehicles { get; init; } = Array.Empty<OemVehicleEntry>();

    /// <summary>Network topology (<c>topology.json</c>, format 2); empty when absent.</summary>
    public IReadOnlyList<OemNetwork> Networks { get; init; } = Array.Empty<OemNetwork>();

    /// <summary>ECU coding definitions (<c>coding.json</c>, format 2); empty when absent.</summary>
    public IReadOnlyList<OemCodingDefinition> Codings { get; init; } = Array.Empty<OemCodingDefinition>();

    /// <summary>Bi-directional controls / actuator tests (<c>actuators.json</c>, format 2); empty when absent.</summary>
    public IReadOnlyList<OemActuatorTest> Actuators { get; init; } = Array.Empty<OemActuatorTest>();

    /// <summary>Reset / relearn functions (<c>resets.json</c>, format 2); empty when absent.</summary>
    public IReadOnlyList<OemResetService> Resets { get; init; } = Array.Empty<OemResetService>();

    /// <summary>Broadcast CAN messages (<c>signals.json</c>, format 2); empty when absent.</summary>
    public IReadOnlyList<OemCanMessage> Signals { get; init; } = Array.Empty<OemCanMessage>();
}

/// <summary>Stable composite-key helpers for package data (ADR-015 §6).</summary>
public static class OemPackageKeys
{
    private const char Separator = '\u001F';

    /// <summary>
    /// Composite identity for a DTC: (<paramref name="packageId"/>, <paramref name="displayCode"/>).
    /// Never key on the numeric trouble code, which OEMs reuse. One canonical form for the data layer,
    /// the FTS index, and <c>PackageOemModule</c>.
    /// </summary>
    public static string DtcKey(string packageId, string displayCode) => $"{packageId}{Separator}{displayCode}";
}

/// <summary>
/// Canonical JSON (de)serialization for OEM package files (<c>manifest.json</c>, <c>ecus.json</c>,
/// <c>dtcs.json</c>, <c>pids.json</c>, <c>services.json</c>, <c>vehicles.json</c>, <c>procedures/*</c>),
/// the single source of truth for the on-disk snake_case shapes (ADR-015). <c>database</c> (loader) and
/// <c>rag-ingest</c> (developer-side packager) must use these helpers — or these exact options — so the
/// shapes stay identical across owners, mirroring <see cref="ScopeJson"/>.
/// <para>Enum values are lowercase snake_case via <see cref="JsonStringEnumConverter"/>;
/// <see cref="SemanticVersion"/> is a plain string via <see cref="SemanticVersionJsonConverter"/>.</para>
/// </summary>
public static class OemPackageJson
{
    /// <summary>Shared options: snake_case property names + snake_case string enums, case-insensitive reads.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower),
            new SemanticVersionJsonConverter(),
        },
        WriteIndented = false,
    };

    /// <summary>Serialize <c>manifest.json</c>.</summary>
    public static string SerializeManifest(OemPackageManifest value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Parse <c>manifest.json</c>; null/empty → null.</summary>
    public static OemPackageManifest? DeserializeManifest(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<OemPackageManifest>(json, Options);

    /// <summary>Serialize a list-shaped package file (<c>ecus.json</c>, <c>dtcs.json</c>, …).</summary>
    public static string SerializeList<T>(IEnumerable<T> values) => JsonSerializer.Serialize(values, Options);

    /// <summary>Parse a list-shaped package file; null/empty/unreadable → empty list.</summary>
    public static IReadOnlyList<T> DeserializeList<T>(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? Array.Empty<T>()
            : JsonSerializer.Deserialize<IReadOnlyList<T>>(json, Options) ?? Array.Empty<T>();

    /// <summary>Serialize a single <c>procedures/&lt;id&gt;.json</c>.</summary>
    public static string SerializeProcedure(OemProcedure value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Parse a single <c>procedures/&lt;id&gt;.json</c>; null/empty → null.</summary>
    public static OemProcedure? DeserializeProcedure(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<OemProcedure>(json, Options);
}
