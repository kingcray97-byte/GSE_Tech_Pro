using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices.Writes;

/// <summary>A reset record and its module, read from a hash-checked installed package.</summary>
public sealed record InstalledReset(OemPackageManifest Manifest, OemResetService Reset, OemEcu? Ecu);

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
    public InstalledReset ReadReset(OemRecordRef record)
    {
        if (!string.Equals(record.Section, DeviceWriteRules.ResetsSection, StringComparison.Ordinal))
            throw Refuse("Only resets can run on a real vehicle in this version.");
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

            var resets = OemPackageJson.DeserializeList<OemResetService>(ReadListed(directory, manifest, DeviceWriteRules.ResetsSection));
            var matches = resets.Where(r => string.Equals(r.Id, record.RecordId, StringComparison.Ordinal)).ToList();
            if (matches.Count != 1)
                throw Refuse("The reset is not in the installed package.");
            var ecus = OemPackageJson.DeserializeList<OemEcu>(ReadListed(directory, manifest, EcusFile));
            return new InstalledReset(manifest, matches[0], ecus.SingleOrDefault(e => string.Equals(e.Id, matches[0].EcuId, StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw Refuse($"The installed package could not be read: {ex.Message}");
        }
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
