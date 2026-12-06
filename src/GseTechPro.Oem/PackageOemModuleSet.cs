using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Oem;

/// <summary>
/// One <see cref="IOemModule"/> that fronts every installed <see cref="PackageOemModule"/>. The
/// registry (<see cref="IOemModuleRegistry"/>) is append-only and first-match, so registering each
/// package separately could not be re-ordered, removed or placed before the generic fallback on reload.
/// This set is registered once, before <c>gse.generic</c>; its contents are swapped atomically by
/// <see cref="OemPackageRegistryLoader.Reload"/>. Within the set the best match is the highest
/// <see cref="OemPackageManifest.Priority"/>, then the highest version, then the lowest package id
/// (ordinal) so the result is deterministic.
/// </summary>
public sealed class PackageOemModuleSet : IOemModule
{
    public const string ModuleId = "oem.packages";

    private volatile PackageOemModule[] _modules = Array.Empty<PackageOemModule>();
    private volatile PackageOemModule? _active;

    /// <inheritdoc />
    public string Id => ModuleId;

    /// <inheritdoc />
    public VehicleRegion? Region => null;

    /// <summary>Union of the packages' makes; empty (= any) as soon as one package accepts any make.</summary>
    public IReadOnlyList<string> SupportedMakes
    {
        get
        {
            var modules = _modules;
            if (modules.Length == 0 || modules.Any(m => m.SupportedMakes.Count == 0))
                return Array.Empty<string>();
            return modules.SelectMany(m => m.SupportedMakes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    /// <summary>Installed package modules in resolution order.</summary>
    public IReadOnlyList<PackageOemModule> Modules => _modules;

    /// <summary>The module chosen by the last <see cref="LoadAsync"/>, or null.</summary>
    public PackageOemModule? ActiveModule => _active;

    /// <summary>The session of <see cref="ActiveModule"/>, or null.</summary>
    public OemPackageSession? ActiveSession => _active?.Session;

    /// <summary>Replaces the contents (thread-safe); orders by priority, version, id.</summary>
    public void Update(IEnumerable<PackageOemModule> modules)
    {
        _modules = modules
            .OrderByDescending(m => m.Priority)
            .ThenByDescending(m => m.Version)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();
        if (_active is { } active && !_modules.Contains(active))
            _active = null;
    }

    /// <summary>The package module that would handle <paramref name="profile"/>, or null.</summary>
    public PackageOemModule? Select(VehicleProfile? profile)
    {
        if (profile is null)
            return null;
        foreach (var module in _modules)
        {
            if (module.CanHandle(profile))
                return module;
        }

        return null;
    }

    /// <inheritdoc />
    public bool CanHandle(VehicleProfile? profile) => Select(profile) is not null;

    /// <inheritdoc />
    public async Task LoadAsync(VehicleProfile profile, IDiagnosticAdapter adapter, CancellationToken cancellationToken = default)
    {
        var module = Select(profile);
        _active = module;
        if (module is null)
            return;

        await module.LoadAsync(profile, adapter, cancellationToken).ConfigureAwait(false);

        // Other matching packages fill DTC text the chosen one lacks (for example one make split into several
        // packages by code range or transport). A companion that fails to open is skipped, never fatal.
        var companions = new List<OemPackageSession>();
        foreach (var other in _modules)
        {
            if (ReferenceEquals(other, module) || !other.CanHandle(profile))
                continue;
            try
            {
                companions.Add(await other
                    .BuildSessionAsync(profile, adapter, module.Session?.ReportedEcuIds, cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        module.AttachCompanions(companions);
    }
}

