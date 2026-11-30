using System.IO.Compression;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Oem;

/// <summary>One bundled package the sync installed.</summary>
public sealed record OemBundledInstall(string PackageId, string Name, SemanticVersion Version, string SourcePath);

/// <summary>A bundled file the sync could not read or install (the package in use is unchanged).</summary>
public sealed record OemBundledProblem(string SourcePath, string Message);

/// <summary>What one sync did.</summary>
public sealed record OemBundledSyncResult(
    IReadOnlyList<OemBundledInstall> Installed,
    int Skipped,
    IReadOnlyList<OemBundledProblem> Problems)
{
    public static OemBundledSyncResult Empty { get; } =
        new(Array.Empty<OemBundledInstall>(), 0, Array.Empty<OemBundledProblem>());
}

/// <summary>
/// Installs the OEM packages that ship with the app (setup puts them in <c>{app}\oem-packages</c>) into the
/// machine-wide store, so a new tablet has them and an app update brings newer versions (ADR-015, Phase 11).
/// <para>Rules, so a technician's choices always win over what ships:</para>
/// <list type="bullet">
/// <item>A package this tablet has never had is installed.</item>
/// <item>A package in use is upgraded only when the bundled version is newer than every version the tablet
/// has (active or kept for roll back), so a roll back is not undone by the next start.</item>
/// <item>A package the technician removed is never added back.</item>
/// <item>Only the newest bundled file per package is considered; older bundled files are ignored.</item>
/// </list>
/// Installs go through <see cref="OemPackageStore.InstallAsync(string, CancellationToken)"/>, which validates
/// every file (hashes, schema, engine range); a file that fails is reported and the package in use is untouched.
/// Never throws for a missing folder or bad files.
/// </summary>
public static class OemBundledPackageSync
{
    /// <summary>Folder name next to the app executable that setup fills with <c>.gseoem</c> files.</summary>
    public const string BundledFolderName = "oem-packages";

    /// <summary>Largest manifest.json read when choosing which bundled files to install.</summary>
    private const long MaxManifestBytes = 1024 * 1024;

    /// <summary>Default bundled folder: <c>{app}\oem-packages</c>.</summary>
    public static string DefaultBundledPath => Path.Combine(AppContext.BaseDirectory, BundledFolderName);

    /// <summary>Installs what <paramref name="bundledFolder"/> holds, by the rules above. Runs off the calling thread.</summary>
    public static async Task<OemBundledSyncResult> SyncAsync(
        OemPackageStore store, string bundledFolder, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(bundledFolder) || !Directory.Exists(bundledFolder))
            return OemBundledSyncResult.Empty;

        var problems = new List<OemBundledProblem>();
        var candidates = await Task.Run(() => ReadCandidates(bundledFolder, problems), cancellationToken).ConfigureAwait(false);

        var installed = new List<OemBundledInstall>();
        var skipped = 0;
        var known = store.List();
        foreach (var (path, manifest) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ShouldInstall(manifest, known))
            {
                skipped++;
                continue;
            }

            try
            {
                var info = await store.InstallAsync(path, cancellationToken).ConfigureAwait(false);
                installed.Add(new OemBundledInstall(info.Id, info.Name, info.Version, path));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var message = ex is OemPackageException oem && oem.Errors.Count > 0 ? oem.Errors[0] : ex.Message;
                problems.Add(new OemBundledProblem(path, message));
            }
        }

        return new OemBundledSyncResult(installed, skipped, problems);
    }

    /// <summary>
    /// True when <paramref name="bundled"/> should be installed given what the store lists (pure; see the class rules).
    /// </summary>
    public static bool ShouldInstall(OemPackageManifest bundled, IReadOnlyList<OemPackageInfo> known)
    {
        ArgumentNullException.ThrowIfNull(bundled);
        var versions = known.Where(i => i.Id == bundled.Id).ToList();
        if (versions.Count == 0)
            return true; // never had it

        if (!versions.Any(i => i.IsActive))
            return false; // the technician removed it: do not add it back

        return versions.All(i => bundled.Version > i.Version);
    }

    /// <summary>The newest readable manifest per package id (files that cannot be read are reported).</summary>
    private static List<(string Path, OemPackageManifest Manifest)> ReadCandidates(
        string folder, List<OemBundledProblem> problems)
    {
        var newest = new Dictionary<string, (string Path, OemPackageManifest Manifest)>(StringComparer.Ordinal);
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.gseoem", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add(new OemBundledProblem(folder, ex.Message));
            return new();
        }

        foreach (var file in files)
        {
            var manifest = TryReadManifest(file, out var error);
            if (manifest is null)
            {
                problems.Add(new OemBundledProblem(file, error ?? "manifest.json could not be read."));
                continue;
            }

            if (!newest.TryGetValue(manifest.Id, out var current) || manifest.Version > current.Manifest.Version)
                newest[manifest.Id] = (file, manifest);
        }

        return newest.Values.OrderBy(c => c.Manifest.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Reads only manifest.json from a package zip (cheap; full validation happens at install).</summary>
    internal static OemPackageManifest? TryReadManifest(string path, out string? error)
    {
        error = null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry(OemPackageLayout.ManifestFile);
            if (entry is null)
            {
                error = "The file has no manifest.json.";
                return null;
            }

            if (entry.Length > MaxManifestBytes)
            {
                error = "manifest.json is too large.";
                return null;
            }

            using var reader = new StreamReader(entry.Open());
            var manifest = OemPackageJson.DeserializeManifest(reader.ReadToEnd());
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
            {
                error = "manifest.json has no package id.";
                return null;
            }

            return manifest;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            error = $"Not a readable package: {ex.Message}";
            return null;
        }
    }
}
