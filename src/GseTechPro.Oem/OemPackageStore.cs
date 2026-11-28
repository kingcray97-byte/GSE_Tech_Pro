using System.Security.Cryptography;
using System.Text.Json;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Oem.Internal;

namespace GseTechPro.Oem;

/// <summary>
/// DTC/PID text lookups over the installed packages' FTS5 index. The UI and AI tools consume this
/// (implemented by <see cref="OemPackageStore"/>); results only cover the active version of each package.
/// </summary>
public interface IOemPackageQuery
{
    /// <summary>Exact display code in one package (case-insensitive), or null.</summary>
    OemDtcHit? FindDtc(string packageId, string displayCode);

    /// <summary>Exact display code across all active packages.</summary>
    IReadOnlyList<OemDtcHit> FindDtcByCode(string displayCode);

    /// <summary>Full-text DTC search (best match first).</summary>
    IReadOnlyList<OemDtcHit> SearchDtcs(string query, string? packageId = null, int limit = 50);

    /// <summary>Exact PID id in one package, or null.</summary>
    OemPidHit? FindPid(string packageId, string pidId);

    /// <summary>Full-text PID search.</summary>
    IReadOnlyList<OemPidHit> SearchPids(string query, string? packageId = null, int limit = 50);

    /// <summary>Async wrapper of <see cref="FindDtc"/> (runs off the calling thread).</summary>
    Task<OemDtcHit?> FindDtcAsync(string packageId, string displayCode, CancellationToken cancellationToken = default);

    /// <summary>Async wrapper of <see cref="SearchDtcs"/> (runs off the calling thread).</summary>
    Task<IReadOnlyList<OemDtcHit>> SearchDtcsAsync(string query, string? packageId = null, int limit = 50,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Installs OEM packages (<c>.gseoem</c> zip, or an unpacked directory) under
/// <c>&lt;root&gt;\&lt;id&gt;\&lt;version&gt;\</c> and tracks the active/previous version per id in
/// <c>&lt;root&gt;\&lt;id&gt;\state.json</c>. Installs are atomic (unpack to <c>&lt;root&gt;\.tmp</c>, then
/// move), versions are immutable, the previous version is kept for rollback, and remove is soft (rule 10).
/// The FTS5 index lives in <c>&lt;root&gt;\oem-index.db</c> and is built lazily/at install.
/// <para>All mutating methods are serialized; query methods are safe to call from any thread.
/// <see cref="PackagesChanged"/> is raised on the thread that completed the operation, after the state
/// is committed â€” marshal to the UI thread in the handler.</para>
/// </summary>
public sealed class OemPackageStore : IOemPackageStore, IOemPackageQuery
{
    private const string StateFileName = "state.json";
    private const string TempDirectoryName = ".tmp";
    private const string IndexFileName = "oem-index.db";

    private static readonly JsonSerializerOptions StateJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    private readonly string _root;
    private readonly OemPackageLoader _loader;
    private readonly OemPackageIndex _index;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly object _indexSync = new();
    private Dictionary<string, PackageState> _states = new(StringComparer.Ordinal);
    private bool _indexReady;

    /// <param name="rootPath">Package root; null = <see cref="OemPackageLayout.DefaultRootPath"/>.</param>
    /// <param name="loader">Loader used for validation and opening; null = default loader.</param>
    public OemPackageStore(string? rootPath = null, OemPackageLoader? loader = null)
    {
        _root = Path.GetFullPath(rootPath ?? OemPackageLayout.DefaultRootPath);
        _loader = loader ?? new OemPackageLoader();
        _index = new OemPackageIndex(Path.Combine(_root, IndexFileName));
        Directory.CreateDirectory(_root);
        Scan();
    }

    /// <summary>The package root directory.</summary>
    public string RootPath => _root;

    /// <summary>The loader used by this store.</summary>
    public OemPackageLoader Loader => _loader;

    /// <summary>The raw index (advanced use; prefer the <see cref="IOemPackageQuery"/> methods, which index lazily).</summary>
    public OemPackageIndex Index => _index;

    /// <summary>Packages that could not be indexed on the last reconcile (package id â†’ message).</summary>
    public IReadOnlyDictionary<string, string> IndexProblems { get; private set; } =
        new Dictionary<string, string>();

    /// <inheritdoc />
    public event EventHandler<OemPackagesChangedEventArgs>? PackagesChanged;

    /// <summary>Directory holding one installed version.</summary>
    public string GetInstallPath(string packageId, SemanticVersion version) =>
        Path.Combine(_root, packageId, version.ToString());

    // ---------- listing ----------

    /// <inheritdoc />
    public IReadOnlyList<OemPackageInfo> List()
    {
        PackageState[] snapshot;
        lock (_sync)
            snapshot = _states.Values.OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();

        var result = new List<OemPackageInfo>();
        foreach (var state in snapshot)
        {
            if (state.Active is { } active && state.Manifests.TryGetValue(active, out var current))
                result.Add(ToInfo(state, current, isActive: true));
            if (state.Previous is { } previous && state.Manifests.TryGetValue(previous, out var old))
                result.Add(ToInfo(state, old, isActive: false));
        }

        return result;
    }

    /// <inheritdoc />
    public OemPackageInfo? Get(string packageId)
    {
        lock (_sync)
        {
            if (_states.TryGetValue(packageId, out var state) &&
                state.Active is { } active && state.Manifests.TryGetValue(active, out var manifest))
                return ToInfo(state, manifest, isActive: true);
        }

        return null;
    }

    /// <summary>Manifests of every active package (cheap; no content is parsed).</summary>
    public IReadOnlyList<OemPackageManifest> GetActiveManifests()
    {
        lock (_sync)
        {
            var result = new List<OemPackageManifest>();
            foreach (var state in _states.Values.OrderBy(s => s.Id, StringComparer.Ordinal))
            {
                if (state.Active is { } active && state.Manifests.TryGetValue(active, out var manifest))
                    result.Add(manifest);
            }

            return result;
        }
    }

    /// <summary>Validates and opens the active version of a package (re-verifying hashes), or null when none.</summary>
    public OemLoadedPackage? OpenActive(string packageId)
    {
        var info = Get(packageId);
        return info is null ? null : _loader.Open(info.InstallPath);
    }

    /// <summary>Re-reads the package tree from disk (e.g. after another process changed it) and raises <see cref="PackagesChanged"/>.</summary>
    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                Scan();
                lock (_indexSync)
                    _indexReady = false;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Raise(null, "reloaded");
    }

    // ---------- install / remove / rollback ----------

    /// <inheritdoc />
    public Task<OemPackageInfo> InstallAsync(string packagePath, CancellationToken cancellationToken = default) =>
        InstallAsync(packagePath, OemInstallOptions.Default, cancellationToken);

    /// <summary>
    /// Installs <paramref name="packagePath"/>. Same version + same content is a no-op (idempotent);
    /// same version with different content, or a lower version without
    /// <see cref="OemInstallOptions.AllowDowngrade"/>, is refused.
    /// </summary>
    /// <exception cref="OemPackageException">Validation, version policy, or index failure; nothing is activated.</exception>
    public async Task<OemPackageInfo> InstallAsync(
        string packagePath, OemInstallOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        (OemPackageInfo Info, bool Changed) outcome;
        try
        {
            outcome = await Task.Run(() => InstallCore(packagePath, options, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (outcome.Changed)
            Raise(outcome.Info.Id, "installed");
        return outcome.Info;
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var changed = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            changed = await Task.Run(() =>
            {
                PackageState? state;
                lock (_sync)
                    _states.TryGetValue(packageId, out state);
                if (state?.Active is not { } active)
                    return false;

                var updated = state.With(active: null, previous: active);
                SaveState(updated);
                Commit(updated);
                TryIndex(() => _index.SetActive(packageId, null));
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (changed)
            Raise(packageId, "removed");
    }

    /// <inheritdoc />
    public async Task RollbackAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var changed = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            changed = await Task.Run(() =>
            {
                PackageState? state;
                lock (_sync)
                    _states.TryGetValue(packageId, out state);
                if (state?.Previous is not { } previous)
                    return false;

                var directory = GetInstallPath(packageId, previous);
                var opened = _loader.Open(directory);
                EnsureIndexed(packageId, previous, opened);

                var updated = state.With(active: previous, previous: state.Active);
                SaveState(updated);
                Commit(updated);
                _index.SetActive(packageId, previous);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (changed)
            Raise(packageId, "rolled back");
    }

    private (OemPackageInfo Info, bool Changed) InstallCore(
        string packagePath, OemInstallOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var analysis = _loader.AnalyzeForInstall(packagePath);
        if (analysis.Errors.Count > 0 || analysis.Manifest is null)
        {
            throw new OemPackageException(
                $"Package rejected: {analysis.Errors.FirstOrDefault() ?? "unknown error"}", analysis.Errors.ToArray());
        }

        var manifest = analysis.Manifest;
        var id = manifest.Id;
        var version = manifest.Version;

        PackageState? existing;
        lock (_sync)
            _states.TryGetValue(id, out existing);
        var state = existing ?? new PackageState(id);

        var target = GetInstallPath(id, version);
        var targetExists = Directory.Exists(target);
        if (targetExists && !ManifestMatches(target, analysis.ManifestSha256))
        {
            throw new OemPackageException(
                $"Version {version} of '{id}' is already installed with different contents; bump the package version.");
        }

        if (state.Active is { } active)
        {
            if (active == version)
            {
                // Idempotent re-install: make sure the index is intact and report the current state.
                var current = _loader.Open(target);
                EnsureIndexed(id, version, current);
                _index.SetActive(id, version);
                return (ToInfo(state, manifest, isActive: true), false);
            }

            if (version < active && !options.AllowDowngrade)
            {
                throw new OemPackageException(
                    $"Refusing to downgrade '{id}' from {active} to {version}. Re-install with downgrades allowed if intended.");
            }
        }

        var createdTarget = false;
        if (!targetExists)
        {
            var temp = Path.Combine(_root, TempDirectoryName, Guid.NewGuid().ToString("N"));
            try
            {
                CleanStaleTemp();
                _loader.Extract(analysis.RootPath, temp, manifest);
                Directory.CreateDirectory(Path.Combine(_root, id));
                Directory.Move(temp, target);
                createdTarget = true;
            }
            catch
            {
                TryDeleteDirectory(temp);
                throw;
            }
        }

        OemLoadedPackage content;
        try
        {
            content = _loader.Open(target);
            _index.ReplacePackage(id, version, content.Dtcs, content.Pids);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (createdTarget)
                TryDeleteDirectory(target);
            TryIndex(() => _index.RemovePackage(id, version));
            throw new OemPackageException(
                $"Could not index '{id}' {version}; the previous version stays active. {ex.Message}", null, ex);
        }

        var previous = state.Active is { } a && a != version ? a : state.Previous;
        if (previous == version)
            previous = null;
        var updated = state.With(active: version, previous: previous);
        updated.Manifests[version] = manifest;
        try
        {
            SaveState(updated);
        }
        catch
        {
            if (createdTarget)
                TryDeleteDirectory(target);
            TryIndex(() => _index.RemovePackage(id, version));
            throw;
        }

        Commit(updated);
        TryIndex(() => _index.SetActive(id, version));
        Prune(updated);
        return (ToInfo(updated, manifest, isActive: true), true);
    }

    // ---------- index (lazy) ----------

    /// <inheritdoc />
    public OemDtcHit? FindDtc(string packageId, string displayCode)
    {
        EnsureIndexReady();
        return _index.FindDtc(packageId, displayCode);
    }

    /// <inheritdoc />
    public IReadOnlyList<OemDtcHit> FindDtcByCode(string displayCode)
    {
        EnsureIndexReady();
        return _index.FindDtcByCode(displayCode);
    }

    /// <inheritdoc />
    public IReadOnlyList<OemDtcHit> SearchDtcs(string query, string? packageId = null, int limit = 50)
    {
        EnsureIndexReady();
        return _index.SearchDtcs(query, packageId, limit);
    }

    /// <inheritdoc />
    public OemPidHit? FindPid(string packageId, string pidId)
    {
        EnsureIndexReady();
        return _index.FindPid(packageId, pidId);
    }

    /// <inheritdoc />
    public IReadOnlyList<OemPidHit> SearchPids(string query, string? packageId = null, int limit = 50)
    {
        EnsureIndexReady();
        return _index.SearchPids(query, packageId, limit);
    }

    /// <inheritdoc />
    public Task<OemDtcHit?> FindDtcAsync(string packageId, string displayCode, CancellationToken cancellationToken = default) =>
        Task.Run(() => FindDtc(packageId, displayCode), cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<OemDtcHit>> SearchDtcsAsync(
        string query, string? packageId = null, int limit = 50, CancellationToken cancellationToken = default) =>
        Task.Run(() => SearchDtcs(query, packageId, limit), cancellationToken);

    /// <summary>
    /// Brings the index in line with the active packages on disk: indexes any active version that has
    /// no rows (first run, deleted index, schema change), sets the active marks, and drops rows of
    /// packages that are no longer installed. Runs once, lazily, on the first query.
    /// </summary>
    private void EnsureIndexReady()
    {
        if (_indexReady)
            return;

        lock (_indexSync)
        {
            if (_indexReady)
                return;

            var problems = new Dictionary<string, string>();
            PackageState[] states;
            lock (_sync)
                states = _states.Values.ToArray();

            var live = new HashSet<(string, SemanticVersion)>();
            foreach (var state in states)
            {
                foreach (var version in new[] { state.Active, state.Previous })
                {
                    if (version is { } v)
                        live.Add((state.Id, v));
                }

                if (state.Active is not { } active)
                {
                    _index.SetActive(state.Id, null);
                    continue;
                }

                try
                {
                    if (!_index.IsIndexed(state.Id, active))
                        EnsureIndexed(state.Id, active, _loader.Open(GetInstallPath(state.Id, active)));
                    _index.SetActive(state.Id, active);
                }
                catch (OemPackageException ex)
                {
                    problems[state.Id] = ex.Message;
                    _index.SetActive(state.Id, null);
                }
            }

            foreach (var (id, version) in _index.IndexedPackages())
            {
                if (!live.Contains((id, version)))
                    _index.RemovePackage(id, version);
            }

            IndexProblems = problems;
            _indexReady = true;
        }
    }

    private void EnsureIndexed(string packageId, SemanticVersion version, OemLoadedPackage content)
    {
        if (!_index.IsIndexed(packageId, version))
            _index.ReplacePackage(packageId, version, content.Dtcs, content.Pids);
    }

    // ---------- state on disk ----------

    private void Scan()
    {
        var states = new Dictionary<string, PackageState>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            var id = Path.GetFileName(directory);
            if (id.StartsWith('.') || !PackagePathRules.IsSafeId(id, lowerCaseOnly: true))
                continue;

            var stateFile = Path.Combine(directory, StateFileName);
            if (!File.Exists(stateFile))
                continue;

            try
            {
                var raw = JsonSerializer.Deserialize<StateFile>(File.ReadAllText(stateFile), StateJson);
                if (raw is null)
                    continue;

                var state = new PackageState(id);
                var active = ParseVersion(raw.Active);
                var previous = ParseVersion(raw.Previous);
                foreach (var version in new[] { active, previous })
                {
                    if (version is not { } v)
                        continue;
                    var manifest = ReadManifest(id, v);
                    if (manifest is not null)
                        state.Manifests[v] = manifest;
                }

                state = state.With(
                    active: active is { } a && state.Manifests.ContainsKey(a) ? a : null,
                    previous: previous is { } p && state.Manifests.ContainsKey(p) ? p : null);
                states[id] = state;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A broken state file hides that package only; it never blocks the others.
            }
        }

        lock (_sync)
            _states = states;
    }

    private OemPackageManifest? ReadManifest(string id, SemanticVersion version)
    {
        var path = Path.Combine(GetInstallPath(id, version), OemPackageLayout.ManifestFile);
        try
        {
            var manifest = OemPackageJson.DeserializeManifest(File.ReadAllText(path));
            return manifest is not null && manifest.Id == id && manifest.Version == version ? manifest : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void SaveState(PackageState state)
    {
        var directory = Path.Combine(_root, state.Id);
        Directory.CreateDirectory(directory);
        var file = new StateFile { Active = state.Active?.ToString(), Previous = state.Previous?.ToString() };
        var path = Path.Combine(directory, StateFileName);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, StateJson));
        File.Move(temp, path, overwrite: true);
    }

    private void Commit(PackageState state)
    {
        lock (_sync)
        {
            var next = new Dictionary<string, PackageState>(_states, StringComparer.Ordinal) { [state.Id] = state };
            _states = next;
        }
    }

    private void Prune(PackageState state)
    {
        // Only versions that are neither active nor the rollback target are superseded.
        var directory = Path.Combine(_root, state.Id);
        try
        {
            foreach (var versionDirectory in Directory.EnumerateDirectories(directory))
            {
                var version = ParseVersion(Path.GetFileName(versionDirectory));
                if (version is not { } v || v == state.Active || v == state.Previous)
                    continue;
                TryIndex(() => _index.RemovePackage(state.Id, v));
                TryDeleteDirectory(versionDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; leftovers are harmless.
        }
    }

    private void CleanStaleTemp()
    {
        var temp = Path.Combine(_root, TempDirectoryName);
        if (!Directory.Exists(temp))
            return;

        foreach (var directory in Directory.EnumerateDirectories(temp))
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) > TimeSpan.FromDays(1))
                TryDeleteDirectory(directory);
        }
    }

    private static bool ManifestMatches(string installedDirectory, string? incomingSha256)
    {
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(installedDirectory, OemPackageLayout.ManifestFile));
            return string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), incomingSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SemanticVersion? ParseVersion(string? text) =>
        SemanticVersion.TryParse(text, out var version) && version.ToString() == text ? version : null;

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort inside the package tree only.
        }
    }

    private static void TryIndex(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            // The index is derived data; the next lazy reconcile repairs it.
        }
    }

    private OemPackageInfo ToInfo(PackageState state, OemPackageManifest manifest, bool isActive) => new()
    {
        Id = manifest.Id,
        Name = manifest.Name,
        Version = manifest.Version,
        Tier = manifest.Tier,
        InstallPath = GetInstallPath(manifest.Id, manifest.Version),
        IsActive = isActive,
        PreviousVersion = isActive ? state.Previous?.ToString() : null,
    };

    private void Raise(string? packageId, string reason) =>
        PackagesChanged?.Invoke(this, new OemPackagesChangedEventArgs { PackageId = packageId, Reason = reason });

    // ---------- state types ----------

    private sealed class StateFile
    {
        public string? Active { get; set; }
        public string? Previous { get; set; }
    }

    private sealed class PackageState
    {
        public PackageState(string id) => Id = id;

        public string Id { get; }
        public SemanticVersion? Active { get; private init; }
        public SemanticVersion? Previous { get; private init; }
        public Dictionary<SemanticVersion, OemPackageManifest> Manifests { get; private init; } = new();

        public PackageState With(SemanticVersion? active, SemanticVersion? previous) => new(Id)
        {
            Active = active,
            Previous = previous,
            Manifests = new Dictionary<SemanticVersion, OemPackageManifest>(Manifests),
        };
    }
}

