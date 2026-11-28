using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Oem;

/// <summary>
/// Keeps the app's <see cref="IOemModuleRegistry"/> in step with the installed packages. Call
/// <see cref="Initialize"/> at startup <b>before</b> registering the generic fallback module so the
/// package set sits ahead of it. <see cref="Reload"/> (also triggered by the store's
/// <c>PackagesChanged</c> event) rebuilds the set in place — added, upgraded and removed packages take
/// effect without restarting the app, and the registration position never changes.
/// </summary>
public sealed class OemPackageRegistryLoader : IDisposable
{
    private readonly IOemPackageStore _store;
    private readonly IOemModuleRegistry _registry;
    private readonly OemPackageLoader _loader;
    private readonly bool _autoReload;
    private readonly object _gate = new();
    private bool _subscribed;

    public OemPackageRegistryLoader(
        IOemPackageStore store, IOemModuleRegistry registry, OemPackageLoader? loader = null, bool autoReload = true)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _loader = loader ?? (store as OemPackageStore)?.Loader ?? new OemPackageLoader();
        _autoReload = autoReload;
    }

    /// <summary>The registered set (selection, <see cref="PackageOemModuleSet.ActiveSession"/>).</summary>
    public PackageOemModuleSet Modules { get; } = new();

    /// <summary>Registers the set and loads the installed packages; subscribes to store changes when enabled.</summary>
    public void Initialize()
    {
        Reload();
        if (_autoReload)
        {
            lock (_gate)
            {
                if (!_subscribed)
                {
                    _store.PackagesChanged += OnPackagesChanged;
                    _subscribed = true;
                }
            }
        }
    }

    /// <summary>
    /// Rebuilds the module set from the store's active packages (only manifests are read, so this is
    /// cheap) and re-registers it (replace in place). Unchanged package versions keep their module
    /// instance and session.
    /// </summary>
    public void Reload()
    {
        lock (_gate)
        {
            var existing = Modules.Modules.ToDictionary(m => (m.Id, m.Version));
            var next = new List<PackageOemModule>();
            foreach (var info in _store.List())
            {
                if (!info.IsActive)
                    continue;
                if (existing.TryGetValue((info.Id, info.Version), out var same))
                {
                    next.Add(same);
                    continue;
                }

                var manifest = ReadManifest(info.InstallPath);
                if (manifest is not null && manifest.Id == info.Id && manifest.Version == info.Version)
                    next.Add(new PackageOemModule(manifest, info.InstallPath, _loader));
            }

            Modules.Update(next);
            _registry.Register(Modules);
        }
    }

    /// <summary>The package module that would handle <paramref name="profile"/>, or null.</summary>
    public PackageOemModule? Resolve(VehicleProfile? profile) => Modules.Select(profile);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_subscribed)
            {
                _store.PackagesChanged -= OnPackagesChanged;
                _subscribed = false;
            }
        }
    }

    private void OnPackagesChanged(object? sender, OemPackagesChangedEventArgs e) => Reload();

    private static OemPackageManifest? ReadManifest(string installPath)
    {
        try
        {
            return OemPackageJson.DeserializeManifest(File.ReadAllText(Path.Combine(installPath, OemPackageLayout.ManifestFile)));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
