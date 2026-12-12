using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices.Writes;

/// <summary>A reset or actuator record and its module, read from a hash-checked installed package.</summary>
public sealed record InstalledRecord(OemPackageManifest Manifest, OemResetService? Reset, OemActuatorTest? Actuator, OemEcu? Ecu)
{
    public string Name => Reset?.Name ?? Actuator?.Name ?? "";
    public IReadOnlyList<string> Preconditions => Reset?.Preconditions ?? Actuator?.Preconditions ?? Array.Empty<string>();
    public IReadOnlyList<string> SafetyWarningRefs => Reset?.SafetyWarningRefs ?? Actuator?.SafetyWarningRefs ?? Array.Empty<string>();

    /// <summary>Whether the record may run, and the bytes it describes.</summary>
    public DeviceWritePlan Plan() => Reset is not null
        ? DeviceWriteRules.ForReset(Reset, Ecu, Manifest.Capabilities)
        : DeviceWriteRules.ForActuator(Actuator!, Ecu, Manifest.Capabilities);
}

/// <summary>
/// The host's own look at an installed package (ADR-017 §2.2). It reads only the files a write needs (the whole
/// package can be too big for a 32-bit process) and checks the manifest against the requested hash, then each
/// file against the manifest. The layout names match <c>GseTechPro.Oem.OemPackageLayout</c> (checked by a test).
/// </summary>
public sealed partial class InstalledRecordReader
{
    public const string RootEnvironmentVariable = "GSETECHPRO_OEM_ROOT";
    public const string ManifestFile = "manifest.json";
    public const string EcusFile = "ecus.json";
    public const string StateFile = "state.json";
    private const long MaxFileBytes = 64L * 1024 * 1024;

    private readonly string _root;

    public InstalledRecordReader(string? root = null)
    {
        root ??= Environment.GetEnvironmentVariable(RootEnvironmentVariable);
        _root = Path.GetFullPath(string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GseTechPro", "oem")
            : root.Trim());
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeName();

    /// <exception cref="HostIpcException"><see cref="HostErrorCodes.PolicyRefused"/> when anything does not match.</exception>
    public InstalledRecord Read(OemRecordRef record)
    {
        if (DeviceWriteRules.CapabilityOf(record.Section) is null)
            throw Refuse("Only resets and actuator tests can run on a real vehicle in this version.");
        if (!SafeName().IsMatch(record.PackageId) || !SafeName().IsMatch(record.Version) ||
            record.PackageId.Contains("..") || record.Version.Contains(".."))
            throw Refuse("The package reference is not valid.");

        try
        {
            var packageRoot = Path.Combine(_root, record.PackageId);
            using (var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(packageRoot, StateFile))))
            {
                if (!state.RootElement.TryGetProperty("active", out var active) || active.GetString() != record.Version)
                    throw Refuse("That package version is not the active one on this tablet.");
            }

            var directory = Path.Combine(packageRoot, record.Version);
            var manifestBytes = ReadCapped(Path.Combine(directory, ManifestFile));
            if (!HashMatches(manifestBytes, record.ManifestSha256))
                throw Refuse("The installed package is not the one that was shown.");
            var manifest = OemPackageJson.DeserializeManifest(Text(manifestBytes));
            if (manifest is null || manifest.Id != record.PackageId || manifest.Version.ToString() != record.Version)
                throw Refuse("The installed package does not match its folder.");

            var json = ReadListed(directory, manifest, record.Section);
            var reset = record.Section == DeviceWriteRules.ResetsSection
                ? One(OemPackageJson.DeserializeList<OemResetService>(json), r => r.Id, record.RecordId)
                : null;
            var actuator = record.Section == DeviceWriteRules.ActuatorsSection
                ? One(OemPackageJson.DeserializeList<OemActuatorTest>(json), t => t.Id, record.RecordId)
                : null;
            var ecuId = reset?.EcuId ?? actuator?.EcuId;
            var ecus = OemPackageJson.DeserializeList<OemEcu>(ReadListed(directory, manifest, EcusFile));
            return new InstalledRecord(manifest, reset, actuator, ecus.SingleOrDefault(e => string.Equals(e.Id, ecuId, StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw Refuse($"The installed package could not be read: {ex.Message}");
        }
    }

    private static T One<T>(IReadOnlyList<T> records, Func<T, string> id, string wanted)
    {
        var matches = records.Where(r => string.Equals(id(r), wanted, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : throw Refuse("The function is not in the installed package.");
    }

    private static string ReadListed(string directory, OemPackageManifest manifest, string file)
    {
        var entry = manifest.Files.FirstOrDefault(f => string.Equals(f.Path, file, StringComparison.Ordinal))
            ?? throw Refuse($"The package does not list {file}.");
        var bytes = ReadCapped(Path.Combine(directory, file));
        if (!HashMatches(bytes, entry.Sha256))
            throw Refuse($"{file} was changed after the package was installed.");
        return Text(bytes);
    }

    private static byte[] ReadCapped(string path)
    {
        if (new FileInfo(path).Length > MaxFileBytes)
            throw Refuse($"{Path.GetFileName(path)} is too large.");
        return File.ReadAllBytes(path);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('﻿');

    private static bool HashMatches(byte[] bytes, string? sha256) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase);

    private static HostIpcException Refuse(string message) =>
        new(HostErrorCodes.PolicyRefused, message, DeviceWriteChecks.Package);
}
