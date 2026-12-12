using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem.Internal;

namespace GseTechPro.Oem;

/// <summary>Validation result plus non-blocking warnings (the Core result type has errors only).</summary>
public sealed record OemValidationReport(OemPackageValidationResult Result, IReadOnlyList<string> Warnings);

/// <summary>
/// Validates and opens `.gseoem` packages (a zip, or an unpacked directory with the same layout).
/// Nothing here throws for bad input: every problem becomes a message in the result. Checks: zip-slip
/// and path safety, size/zip-bomb limits, manifest schema, tier, <c>engine_api</c> range, SHA-256 of
/// every listed file, no unlisted/unknown files, and content rules (duplicate DTC display codes,
/// ECU references, service whitelist and the state-changing gate requirements from ADR-015 Â§5).
/// </summary>
public sealed class OemPackageLoader : IOemPackageLoader
{
    private const long ParseCapBytes = 1024 * 1024;

    private static readonly string[] PidScalingKinds =
    {
        OemPidScaling.Linear, OemPidScaling.Enumeration, OemPidScaling.Bitfield, OemPidScaling.String,
    };

    private static readonly string[] ParameterTypes = { "byte", "uint16", "uint32", "bytes", "enum", "string" };

    private readonly OemPackageLimits _limits;

    /// <param name="engineApiVersion">Engine API version of the running build; null = <see cref="OemPackageLayout.CurrentEngineApiVersion"/>.</param>
    /// <param name="limits">Size guards; null = <see cref="OemPackageLimits.Default"/>.</param>
    public OemPackageLoader(SemanticVersion? engineApiVersion = null, OemPackageLimits? limits = null)
    {
        EngineApiVersion = engineApiVersion ?? OemPackageLayout.CurrentEngineApiVersion;
        _limits = limits ?? OemPackageLimits.Default;
    }

    /// <summary>The engine API version packages are checked against.</summary>
    public SemanticVersion EngineApiVersion { get; }

    /// <inheritdoc />
    public OemPackageValidationResult Validate(string packagePath) => ValidateDetailed(packagePath).Result;

    /// <summary>Same as <see cref="Validate"/> but also returns warnings (tier/content mismatches, empty match rules, â€¦).</summary>
    public OemValidationReport ValidateDetailed(string packagePath)
    {
        var analysis = Analyze(packagePath, parseContent: true);
        return analysis.ToReport();
    }

    /// <inheritdoc />
    /// <exception cref="OemPackageException">The package is invalid (see <see cref="OemPackageException.Errors"/>).</exception>
    public OemLoadedPackage Open(string packagePath)
    {
        var analysis = Analyze(packagePath, parseContent: true);
        if (analysis.Errors.Count > 0 || analysis.Loaded is null)
        {
            throw new OemPackageException(
                $"Invalid OEM package: {analysis.Errors.FirstOrDefault() ?? "unknown error"}", analysis.Errors.ToArray());
        }

        return analysis.Loaded;
    }

    /// <summary>Validates without parsing content files (manifest + hashes + structure only).</summary>
    internal PackageAnalysis AnalyzeForInstall(string packagePath) => Analyze(packagePath, parseContent: true);

    /// <summary>
    /// Copies a validated package into <paramref name="destinationDirectory"/>, re-verifying every
    /// file's size and SHA-256 while writing (the source may have changed since validation).
    /// </summary>
    internal void Extract(string packagePath, string destinationDirectory, OemPackageManifest manifest)
    {
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        using var source = PackageSource.Open(Path.GetFullPath(packagePath), _limits.MaxEntries);
        if (source.Problems.Count > 0)
            throw new OemPackageException("Package changed or is unsafe.", source.Problems.ToArray());

        var listed = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        foreach (var entry in source.Entries)
        {
            var isManifest = entry.Path == OemPackageLayout.ManifestFile;
            if (!isManifest && !listed.ContainsKey(entry.Path))
                throw new OemPackageException($"Unlisted file '{entry.Path}' appeared in the package.");

            var target = Path.GetFullPath(Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                throw new OemPackageException($"Entry '{entry.Path}' escapes the install directory.");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = source.OpenRead(entry);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > entry.Length || total > _limits.MaxFileBytes)
                    throw new OemPackageException($"'{entry.Path}' is larger than declared (possible zip bomb).");
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
            }

            if (listed.TryGetValue(entry.Path, out var expected))
            {
                var hex = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (total != expected.SizeBytes || !string.Equals(hex, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new OemPackageException($"'{entry.Path}' changed while installing (hash mismatch).");
            }
        }
    }

    private PackageAnalysis Analyze(string packagePath, bool parseContent)
    {
        var a = new PackageAnalysis();
        try
        {
            if (string.IsNullOrWhiteSpace(packagePath))
            {
                a.Errors.Add("No package path was given.");
                return a;
            }

            var full = Path.GetFullPath(packagePath);
            a.RootPath = full;
            using var source = PackageSource.Open(full, _limits.MaxEntries);
            a.Errors.AddRange(source.Problems);
            if (source.Entries.Count == 0)
            {
                if (source.Problems.Count == 0)
                    a.Errors.Add("Package is empty.");
                return a;
            }

            AnalyzeSource(source, a, parseContent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            a.Errors.Add($"Unexpected failure while validating the package: {ex.Message}");
        }

        return a;
    }

    private void AnalyzeSource(PackageSource source, PackageAnalysis a, bool parseContent)
    {
        // 1. Size guards (header-declared; real reads are capped again while streaming).
        long total = 0;
        foreach (var entry in source.Entries)
        {
            if (entry.Length > _limits.MaxFileBytes)
                a.Errors.Add($"'{entry.Path}' is {entry.Length} bytes; the per-file limit is {_limits.MaxFileBytes}.");
            total += entry.Length;
            if (entry.Length > ParseCapBytes && entry.CompressedLength > 0 &&
                (double)entry.Length / entry.CompressedLength > _limits.MaxCompressionRatio)
                a.Errors.Add($"'{entry.Path}' has a suspicious compression ratio (possible zip bomb).");
            if (!IsAllowedPath(entry.Path))
                a.Errors.Add($"'{entry.Path}' is not an allowed package file (only declarative JSON/text data is accepted).");
        }

        if (total > _limits.MaxTotalBytes)
            a.Errors.Add($"Package is {total} bytes uncompressed; the total limit is {_limits.MaxTotalBytes}.");

        // 2. Manifest.
        var manifestEntry = source.Entries.FirstOrDefault(e => e.Path == OemPackageLayout.ManifestFile);
        if (manifestEntry is null)
        {
            a.Errors.Add("manifest.json is missing.");
            return;
        }

        if (manifestEntry.Length > _limits.MaxManifestBytes)
        {
            a.Errors.Add($"manifest.json is larger than {_limits.MaxManifestBytes} bytes.");
            return;
        }

        var manifestBytes = ReadAllCapped(source, manifestEntry, _limits.MaxManifestBytes, a.Errors);
        if (manifestBytes is null)
            return;

        a.ManifestSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();
        var manifest = ParseManifest(manifestBytes, a.Errors);
        if (manifest is null)
            return;
        a.Manifest = manifest;

        ValidateManifest(manifest, a);

        // 3. Files: listed == present, size + hash.
        var verified = new HashSet<string>(StringComparer.Ordinal);
        var byPath = source.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        foreach (var entry in source.Entries)
        {
            if (entry.Path != OemPackageLayout.ManifestFile && manifest.Files.All(f => f.Path != entry.Path))
                a.Errors.Add($"'{entry.Path}' is in the package but not listed in the manifest.");
        }

        foreach (var file in manifest.Files)
        {
            if (!byPath.TryGetValue(file.Path ?? "", out var entry))
            {
                a.Errors.Add($"'{file.Path}' is listed in the manifest but missing from the package.");
                continue;
            }

            if (entry.Length > _limits.MaxFileBytes)
                continue;

            if (!TryHash(source, entry, out var hex, out var error))
            {
                a.Errors.Add($"'{file.Path}': {error}");
                continue;
            }

            if (entry.Length != file.SizeBytes)
                a.Errors.Add($"'{file.Path}': size {entry.Length} does not match manifest size {file.SizeBytes}.");
            else if (!string.Equals(hex, file.Sha256, StringComparison.OrdinalIgnoreCase))
                a.Errors.Add($"'{file.Path}': SHA-256 mismatch (manifest {Short(file.Sha256)}, actual {Short(hex)}).");
            else
                verified.Add(file.Path!);
        }

        if (!parseContent)
            return;

        // 4. Content.
        var content = new ContentReader(source, verified, a.Errors);
        var ecus = content.ReadList<OemEcu>(OemPackageLayout.EcusFile);
        var dtcs = content.ReadList<OemDtc>(OemPackageLayout.DtcsFile);
        var pids = content.ReadList<OemPid>(OemPackageLayout.PidsFile);
        var services = content.ReadList<OemServiceTemplate>(OemPackageLayout.ServicesFile);
        var vehicles = content.ReadList<OemVehicleEntry>(OemPackageLayout.VehiclesFile);
        var networks = content.ReadList<OemNetwork>(OemPackageLayout.TopologyFile);
        var codings = content.ReadList<OemCodingDefinition>(OemPackageLayout.CodingFile);
        var actuators = content.ReadList<OemActuatorTest>(OemPackageLayout.ActuatorsFile);
        var resets = content.ReadList<OemResetService>(OemPackageLayout.ResetsFile);
        var signals = content.ReadList<OemCanMessage>(OemPackageLayout.SignalsFile);
        var procedures = new List<OemProcedure>();
        foreach (var path in verified.Where(IsProcedurePath).OrderBy(p => p, StringComparer.Ordinal))
        {
            var procedure = content.ReadObject<OemProcedure>(path);
            if (procedure is not null)
            {
                var expected = path[(OemPackageLayout.ProceduresDirectory.Length + 1)..^".json".Length];
                if (!string.Equals(procedure.Id, expected, StringComparison.Ordinal))
                    a.Errors.Add($"{path}: procedure id '{procedure.Id}' must match the file name '{expected}'.");
                procedures.Add(procedure);
            }
        }

        var loaded = new OemLoadedPackage
        {
            Manifest = manifest,
            RootPath = a.RootPath,
            Ecus = ecus,
            Dtcs = dtcs,
            Pids = pids,
            Services = services,
            Procedures = procedures,
            Vehicles = vehicles,
            Networks = networks,
            Codings = codings,
            Actuators = actuators,
            Resets = resets,
            Signals = signals,
        };
        CheckContent(loaded, a);
        a.Loaded = loaded;
    }

    // ---------- manifest ----------

    private static OemPackageManifest? ParseManifest(byte[] bytes, List<string> errors)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("manifest.json: root must be a JSON object.");
                return null;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in doc.RootElement.EnumerateObject())
                names.Add(property.Name);

            var missing = false;
            foreach (var required in new[]
                     { "format_version", "id", "name", "version", "engine_api_min", "engine_api_max", "tier", "files" })
            {
                if (!names.Contains(required))
                {
                    errors.Add($"manifest.json: required field '{required}' is missing.");
                    missing = true;
                }
            }

            if (missing)
                return null;
        }
        catch (JsonException ex)
        {
            errors.Add($"manifest.json is not valid JSON: {ex.Message}");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OemPackageManifest>(bytes, OemPackageJson.Options);
        }
        catch (JsonException ex)
        {
            errors.Add($"manifest.json does not match the schema: {ex.Message}");
            return null;
        }
    }

    private void ValidateManifest(OemPackageManifest m, PackageAnalysis a)
    {
        var errors = a.Errors;

        if (m.FormatVersion < OemPackageLayout.SupportedFormatVersion || m.FormatVersion > OemPackageLayout.MaxSupportedFormatVersion)
            errors.Add($"manifest.json: format_version {m.FormatVersion} is not supported (expected {OemPackageLayout.SupportedFormatVersion}-{OemPackageLayout.MaxSupportedFormatVersion}).");
        else if (m.FormatVersion < OemPackageLayout.ExtendedFormatVersion)
        {
            foreach (var file in m.Files ?? Array.Empty<OemFileEntry>())
            {
                if (file?.Path is { } path && OemPackageLayout.ExtendedFiles.Contains(path, StringComparer.Ordinal))
                    errors.Add($"manifest.json: '{path}' needs format_version {OemPackageLayout.ExtendedFormatVersion}.");
            }
        }

        if (!PackagePathRules.IsSafeId(m.Id ?? "", lowerCaseOnly: true) || m.Id!.EndsWith('.'))
            errors.Add($"manifest.json: id '{m.Id}' must be 1-64 lowercase letters, digits, '.', '_' or '-' and start with a letter or digit.");

        if (string.IsNullOrWhiteSpace(m.Name))
            errors.Add("manifest.json: name must not be empty.");

        if (!OemTiers.IsValid(m.Tier))
            errors.Add($"manifest.json: tier {m.Tier} is invalid (must be 0-3).");

        if (m.EngineApiMin > m.EngineApiMax)
            errors.Add($"manifest.json: engine_api_min {m.EngineApiMin} is greater than engine_api_max {m.EngineApiMax}.");
        else if (!m.EngineApi.Contains(EngineApiVersion))
            errors.Add($"manifest.json: package needs engine API {m.EngineApiMin}..{m.EngineApiMax} but this engine is {EngineApiVersion}.");

        var rules = m.Match ?? new OemMatchRules();
        if (rules.YearMin is { } min && rules.YearMax is { } max && min > max)
            errors.Add($"manifest.json: match year_min {min} is greater than year_max {max}.");
        foreach (var make in rules.Makes ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(make))
                errors.Add("manifest.json: match makes must not contain empty values.");
        }

        if ((rules.Makes ?? Array.Empty<string>()).Count == 0 && (rules.Regions ?? Array.Empty<VehicleRegion>()).Count == 0
            && rules.YearMin is null && rules.YearMax is null)
            a.Warnings.Add("manifest.json: match rules are empty, so this package applies to every vehicle.");

        foreach (var capability in m.Capabilities ?? Array.Empty<string>())
        {
            if (!IsCapabilityName(capability))
                errors.Add($"manifest.json: capability '{capability}' must be lowercase letters, digits, '_', '.' or '-'.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in m.Files ?? Array.Empty<OemFileEntry>())
        {
            if (file is null)
            {
                errors.Add("manifest.json: files contains a null entry.");
                continue;
            }

            var pathError = PackagePathRules.Validate(file.Path ?? "");
            if (pathError is not null)
                errors.Add($"manifest.json: file path '{file.Path}' is unsafe ({pathError}).");
            else if (file.Path == OemPackageLayout.ManifestFile)
                errors.Add("manifest.json: manifest.json cannot be listed in files (it cannot hash itself).");
            else if (!IsAllowedPath(file.Path!))
                errors.Add($"manifest.json: file '{file.Path}' is not an allowed package file.");
            else if (!seen.Add(file.Path!))
                errors.Add($"manifest.json: file '{file.Path}' is listed twice.");

            if (!IsSha256Hex(file.Sha256))
                errors.Add($"manifest.json: file '{file.Path}' has an invalid sha256 (expected 64 hex characters).");
            if (file.SizeBytes < 0)
                errors.Add($"manifest.json: file '{file.Path}' has a negative size.");
        }

        if (string.IsNullOrWhiteSpace(m.Source))
            a.Warnings.Add("manifest.json: source is not recorded (cite the manual/standard the data came from).");
    }

    // ---------- content ----------

    private static void CheckContent(OemLoadedPackage p, PackageAnalysis a)
    {
        var errors = a.Errors;
        var manifest = p.Manifest;

        var ecuIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ecu in p.Ecus)
        {
            if (!PackagePathRules.IsSafeId(ecu.Id ?? "", lowerCaseOnly: false))
                errors.Add($"ecus.json: ECU id '{ecu.Id}' is empty or contains unsupported characters.");
            else if (!ecuIds.Add(ecu.Id!))
                errors.Add($"ecus.json: duplicate ECU id '{ecu.Id}'.");
            if (ecu.AddressingConfidence is not null && !OemConfidence.All.Contains(ecu.AddressingConfidence, StringComparer.Ordinal))
                errors.Add($"ecus.json: ECU '{ecu.Id}' has unknown addressing_confidence '{ecu.AddressingConfidence}'.");
        }

        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dtc in p.Dtcs)
        {
            var code = dtc.DisplayCode;
            if (string.IsNullOrWhiteSpace(code) || code.Length > 128 || code != code.Trim() || code.Any(char.IsControl))
                errors.Add($"dtcs.json: display code '{code}' is empty, too long, or has control/edge whitespace characters.");
            else if (!codes.Add(code))
                errors.Add($"dtcs.json: duplicate DTC display code '{code}' (codes are keyed by package + display code).");
        }

        var pidIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pid in p.Pids)
        {
            if (!PackagePathRules.IsSafeId(pid.Id ?? "", lowerCaseOnly: false))
                errors.Add($"pids.json: PID id '{pid.Id}' is empty or contains unsupported characters.");
            else if (!pidIds.Add(pid.Id!))
                errors.Add($"pids.json: duplicate PID id '{pid.Id}'.");

            if (!PidScalingKinds.Contains(pid.ScalingKind, StringComparer.Ordinal))
                errors.Add($"pids.json: PID '{pid.Id}' has unknown scaling kind '{pid.ScalingKind}'.");
            foreach (var bit in pid.Bits ?? Array.Empty<OemPidBit>())
            {
                if (bit.Bit is < 0 or > 63)
                    errors.Add($"pids.json: PID '{pid.Id}' bit index {bit.Bit} is out of range (0-63).");
            }

            CheckPidRequest(pid, ecuIds, errors);
        }

        var serviceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in p.Services)
            CheckService(service, manifest, serviceIds, errors);

        var procedureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var procedure in p.Procedures)
        {
            if (!PackagePathRules.IsSafeId(procedure.Id ?? "", lowerCaseOnly: false))
                errors.Add($"procedures: id '{procedure.Id}' is empty or contains unsupported characters.");
            else if (!procedureIds.Add(procedure.Id!))
                errors.Add($"procedures: duplicate procedure id '{procedure.Id}'.");
            if (string.IsNullOrWhiteSpace(procedure.Name))
                errors.Add($"procedures: procedure '{procedure.Id}' has no name.");
            if (procedure.SafetyWarningRefs is null || procedure.SafetyWarningRefs.Any(string.IsNullOrWhiteSpace))
                errors.Add($"procedures: procedure '{procedure.Id}' has an empty safety warning reference.");
        }

        for (var i = 0; i < p.Vehicles.Count; i++)
        {
            var vehicle = p.Vehicles[i];
            if (string.IsNullOrWhiteSpace(vehicle.Make) || string.IsNullOrWhiteSpace(vehicle.Model))
                errors.Add($"vehicles.json: entry {i} needs a make and a model.");
            foreach (var ecuId in vehicle.EcuIds ?? Array.Empty<string>())
            {
                if (!ecuIds.Contains(ecuId))
                    errors.Add($"vehicles.json: entry {i} ({vehicle.Make} {vehicle.Model}) references unknown ECU id '{ecuId}'.");
            }
        }

        OemExtendedContentRules.Check(p, ecuIds, procedureIds, a.Errors, a.Warnings);

        // Tier honesty: warnings only; the engine never guesses beyond what the package declares.
        var tier = manifest.Tier;
        if (p.Dtcs.Count == 0)
            a.Warnings.Add("dtcs.json: package has no DTC descriptions.");
        if (tier >= (int)OemPackageTier.PidNames && p.Pids.Count == 0)
            a.Warnings.Add($"Tier {tier} is declared but pids.json has no PIDs.");
        if (tier >= (int)OemPackageTier.Addressing &&
            !p.Ecus.Any(e => e.RequestId is not null || e.TargetAddress is not null))
            a.Warnings.Add($"Tier {tier} is declared but no ECU has CAN or J1939 addressing.");
        if (tier >= (int)OemPackageTier.Procedures && p.Services.Count == 0 && p.Procedures.Count == 0)
            a.Warnings.Add($"Tier {tier} is declared but there are no service templates or procedures.");
    }

    /// <summary>Format-2 request/position fields of a PID (ADR-015 §11). All optional.</summary>
    private static void CheckPidRequest(OemPid pid, IReadOnlySet<string> ecuIds, List<string> errors)
    {
        if (pid.EcuId is not null && !ecuIds.Contains(pid.EcuId))
            errors.Add($"pids.json: PID '{pid.Id}' references unknown ECU id '{pid.EcuId}'.");
        if (pid.Service is < 0 or > 0xFF)
            errors.Add($"pids.json: PID '{pid.Id}' service must be 0x00..0xFF.");
        if (pid.Identifier is < 0 or > 0xFFFF)
            errors.Add($"pids.json: PID '{pid.Id}' identifier must be 0x0000..0xFFFF.");
        if (pid.ByteOffset is < 0 or > 4095)
            errors.Add($"pids.json: PID '{pid.Id}' byte_offset must be 0..4095.");
        if (pid.BitOffset is < 0 or > 7)
            errors.Add($"pids.json: PID '{pid.Id}' bit_offset must be 0..7.");
        if (pid.BitLength is < 1 or > 64)
            errors.Add($"pids.json: PID '{pid.Id}' bit_length must be 1..64.");
        if (pid.ByteOrder is not null && !OemByteOrders.All.Contains(pid.ByteOrder, StringComparer.Ordinal))
            errors.Add($"pids.json: PID '{pid.Id}' has unknown byte_order '{pid.ByteOrder}'.");
    }

    private static void CheckService(
        OemServiceTemplate service, OemPackageManifest manifest, HashSet<string> serviceIds, List<string> errors)
    {
        var id = service.Id;
        if (!PackagePathRules.IsSafeId(id ?? "", lowerCaseOnly: false))
            errors.Add($"services.json: service template id '{id}' is empty or contains unsupported characters.");
        else if (!serviceIds.Add(id!))
            errors.Add($"services.json: duplicate service template id '{id}'.");

        foreach (var parameter in service.Parameters ?? Array.Empty<OemServiceParameter>())
        {
            if (!ParameterTypes.Contains(parameter.Type, StringComparer.Ordinal))
                errors.Add($"services.json: '{id}' parameter '{parameter.Name}' has unknown type '{parameter.Type}'.");
            else if (parameter.Type == "enum" && (parameter.Choices is null || parameter.Choices.Count == 0))
                errors.Add($"services.json: '{id}' enum parameter '{parameter.Name}' has no choices.");
        }

        if (!TryParseUdsServiceId(service.ServiceId, out var sid))
        {
            errors.Add($"services.json: '{id}' uses unknown service id '{service.ServiceId}' (expected \"uds.0xNN\" from the engine whitelist).");
            return;
        }

        switch (UdsPolicy.Classify(sid))
        {
            case OemServiceSafetyClass.Unknown when UdsPolicy.IsObdMode(sid):
                errors.Add($"services.json: '{id}' uses OBD II mode ${sid:X2}; packages cannot carry OBD II modes, which the built-in OBD II functions handle (ADR-015 §5a).");
                break;

            case OemServiceSafetyClass.Unknown:
                errors.Add($"services.json: '{id}' uses service 0x{sid:X2}, which is not in the engine whitelist.");
                break;

            case OemServiceSafetyClass.StateChanging:
                if (!service.IsStateChanging)
                    errors.Add($"services.json: '{id}' uses state-changing service 0x{sid:X2} but is not marked is_state_changing.");
                if (string.IsNullOrWhiteSpace(service.RequiredCapability))
                    errors.Add($"services.json: '{id}' is state-changing and must name a required_capability.");
                else if (!(manifest.Capabilities ?? Array.Empty<string>()).Contains(service.RequiredCapability, StringComparer.Ordinal))
                    errors.Add($"services.json: '{id}' requires capability '{service.RequiredCapability}', which the manifest does not declare.");
                if (service.SafetyWarningRefs is null || service.SafetyWarningRefs.Count == 0 ||
                    service.SafetyWarningRefs.Any(string.IsNullOrWhiteSpace))
                    errors.Add($"services.json: '{id}' is state-changing and must carry at least one safety_warning_refs entry.");
                break;
        }
    }

    internal static bool TryParseUdsServiceId(string? text, out byte serviceId)
    {
        serviceId = 0;
        const string prefix = "uds.0x";
        if (text is null || !text.StartsWith(prefix, StringComparison.Ordinal) || text.Length != prefix.Length + 2)
            return false;
        return byte.TryParse(text.AsSpan(prefix.Length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out serviceId);
    }

    // ---------- helpers ----------

    private static bool IsAllowedPath(string path)
    {
        switch (path)
        {
            case OemPackageLayout.ManifestFile:
            case OemPackageLayout.EcusFile:
            case OemPackageLayout.DtcsFile:
            case OemPackageLayout.PidsFile:
            case OemPackageLayout.ServicesFile:
            case OemPackageLayout.VehiclesFile:
            case OemPackageLayout.TopologyFile:
            case OemPackageLayout.CodingFile:
            case OemPackageLayout.ActuatorsFile:
            case OemPackageLayout.ResetsFile:
            case OemPackageLayout.SignalsFile:
                return true;
        }

        if (IsProcedurePath(path))
            return true;

        return path.StartsWith(OemPackageLayout.StringsDirectory + "/", StringComparison.Ordinal) &&
               (path.EndsWith(".json", StringComparison.Ordinal) || path.EndsWith(".txt", StringComparison.Ordinal));
    }

    private static bool IsProcedurePath(string path) =>
        path.StartsWith(OemPackageLayout.ProceduresDirectory + "/", StringComparison.Ordinal) &&
        path.EndsWith(".json", StringComparison.Ordinal) &&
        path.AsSpan(OemPackageLayout.ProceduresDirectory.Length + 1).IndexOf('/') < 0;

    private static bool IsCapabilityName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || !char.IsAsciiLetterLower(value[0]))
            return false;
        return value.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '_' or '.' or '-');
    }

    private static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string Short(string? value) =>
        string.IsNullOrEmpty(value) ? "(none)" : value.Length <= 12 ? value : value[..12] + "â€¦";

    private static byte[]? ReadAllCapped(PackageSource source, PackageEntry entry, long cap, List<string> errors)
    {
        try
        {
            using var stream = source.OpenRead(entry);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > cap || buffer.Length + read > entry.Length)
                {
                    errors.Add($"'{entry.Path}' is larger than declared or allowed.");
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"'{entry.Path}' could not be read: {ex.Message}");
            return null;
        }
    }

    private static bool TryHash(PackageSource source, PackageEntry entry, out string hex, out string error)
    {
        hex = "";
        error = "";
        try
        {
            using var stream = source.OpenRead(entry);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > entry.Length)
                {
                    error = "decompresses to more than its declared size (possible zip bomb).";
                    return false;
                }

                hash.AppendData(buffer, 0, read);
            }

            if (total != entry.Length)
            {
                error = "is shorter than its declared size.";
                return false;
            }

            hex = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            error = $"could not be read: {ex.Message}";
            return false;
        }
    }

    private sealed class ContentReader
    {
        private readonly PackageSource _source;
        private readonly HashSet<string> _verified;
        private readonly List<string> _errors;

        public ContentReader(PackageSource source, HashSet<string> verified, List<string> errors)
        {
            _source = source;
            _verified = verified;
            _errors = errors;
        }

        public IReadOnlyList<T> ReadList<T>(string path) where T : class
        {
            if (!_verified.Contains(path))
                return Array.Empty<T>();

            try
            {
                var entry = _source.Entries.First(e => e.Path == path);
                using var stream = _source.OpenRead(entry);
                var list = JsonSerializer.Deserialize<List<T?>>(stream, OemPackageJson.Options);
                if (list is null)
                    return Array.Empty<T>();
                if (list.Any(item => item is null))
                {
                    _errors.Add($"{path}: array contains a null entry.");
                    return Array.Empty<T>();
                }

                return list!;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
            {
                _errors.Add($"{path} does not match the schema: {ex.Message}");
                return Array.Empty<T>();
            }
        }

        public T? ReadObject<T>(string path) where T : class
        {
            if (!_verified.Contains(path))
                return null;

            try
            {
                var entry = _source.Entries.First(e => e.Path == path);
                using var stream = _source.OpenRead(entry);
                var value = JsonSerializer.Deserialize<T>(stream, OemPackageJson.Options);
                if (value is null)
                    _errors.Add($"{path}: expected a JSON object.");
                return value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
            {
                _errors.Add($"{path} does not match the schema: {ex.Message}");
                return null;
            }
        }
    }
}

/// <summary>Internal analysis result shared by the loader and the store.</summary>
internal sealed class PackageAnalysis
{
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public OemPackageManifest? Manifest { get; set; }
    public OemLoadedPackage? Loaded { get; set; }
    public string RootPath { get; set; } = "";
    public string? ManifestSha256 { get; set; }

    public OemValidationReport ToReport() => new(
        new OemPackageValidationResult
        {
            IsValid = Errors.Count == 0,
            Errors = Errors.ToArray(),
            Manifest = Manifest,
        },
        Warnings.ToArray());
}

