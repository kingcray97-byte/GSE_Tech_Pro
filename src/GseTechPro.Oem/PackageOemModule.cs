using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Oem;

/// <summary>
/// What a package contributes to one diagnostic session (set by <see cref="PackageOemModule.LoadAsync"/>):
/// its ECUs, PIDs, service templates, procedures and DTC text, plus provenance. Read-only; the engine
/// still gates every state-changing request (the package only declares templates).
/// </summary>
public sealed record OemPackageSession
{
    public string PackageId { get; init; } = "";
    public string PackageName { get; init; } = "";
    public SemanticVersion Version { get; init; }

    /// <summary>Quality tier (0-3); <see cref="TierBadge"/> is the UI text.</summary>
    public int Tier { get; init; }
    public string TierBadge => OemTiers.Badge(Tier);

    public VehicleProfile Profile { get; init; } = new();

    /// <summary>True when the adapter used for the session is the simulator.</summary>
    public bool IsSimulatedAdapter { get; init; }

    public IReadOnlyList<OemEcu> Ecus { get; init; } = Array.Empty<OemEcu>();
    public IReadOnlyList<OemPid> Pids { get; init; } = Array.Empty<OemPid>();
    public IReadOnlyList<OemServiceTemplate> Services { get; init; } = Array.Empty<OemServiceTemplate>();
    public IReadOnlyList<OemProcedure> Procedures { get; init; } = Array.Empty<OemProcedure>();

    /// <summary>DTC text keyed by display code (case-insensitive).</summary>
    public IReadOnlyDictionary<string, OemDtc> Dtcs { get; init; } =
        new Dictionary<string, OemDtc>(StringComparer.OrdinalIgnoreCase);

    /// <summary>ECU ids the adapter reported, or null when it could not be asked.</summary>
    public IReadOnlyList<string>? ReportedEcuIds { get; init; }

    /// <summary>Package ECU ids that the adapter also reported.</summary>
    public IReadOnlyList<string> MatchedEcuIds { get; init; } = Array.Empty<string>();

    /// <summary>
    /// For packages whose match rules name ECUs: true/false when the adapter's report satisfied /
    /// did not satisfy them; null when no ECU rule exists or the adapter could not be asked.
    /// </summary>
    public bool? EcuRulesSatisfied { get; init; }

    /// <summary>Package DTC text for <paramref name="displayCode"/>, or null (never invented).</summary>
    public OemDtc? LookupDtc(string displayCode) =>
        Dtcs.TryGetValue(displayCode?.Trim() ?? "", out var dtc) ? dtc : null;
}

/// <summary>
/// An <see cref="IOemModule"/> built from an installed package's manifest (ADR-015). Matching is driven
/// by the manifest's <see cref="OemMatchRules"/>; content is loaded lazily and off the calling thread
/// in <see cref="LoadAsync"/>, which re-verifies the package hashes.
/// <para>Match semantics (same strictness as the shared <see cref="IOemModule"/> rule): a constrained
/// dimension needs a known profile value — make, year (when a year bound exists) and region must be
/// present and match. <b>Protocol is the exception:</b> manual selection leaves it unknown until the
/// adapter connects, so a null profile protocol passes and only a known, different protocol rejects.
/// <c>EcuIds</c> rules need a connected adapter and are evaluated in <see cref="LoadAsync"/>.</para>
/// </summary>
public sealed class PackageOemModule : IOemModule
{
    private readonly OemPackageLoader _loader;
    private volatile OemPackageSession? _session;

    public PackageOemModule(OemPackageManifest manifest, string installPath, OemPackageLoader? loader = null)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        InstallPath = installPath ?? throw new ArgumentNullException(nameof(installPath));
        _loader = loader ?? new OemPackageLoader();
        SupportedMakes = (manifest.Match?.Makes ?? Array.Empty<string>()).ToArray();
        var regions = manifest.Match?.Regions ?? Array.Empty<VehicleRegion>();
        Region = regions.Count == 1 ? regions[0] : null;
    }

    public OemPackageManifest Manifest { get; }
    public string InstallPath { get; }
    public int Priority => Manifest.Priority;
    public SemanticVersion Version => Manifest.Version;
    public int Tier => Manifest.Tier;

    /// <inheritdoc />
    public string Id => Manifest.Id;

    /// <summary>The single region when the package targets exactly one; null otherwise (see <see cref="CanHandle"/>).</summary>
    public VehicleRegion? Region { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> SupportedMakes { get; }

    /// <summary>The session built by the last <see cref="LoadAsync"/>, or null.</summary>
    public OemPackageSession? Session => _session;

    /// <inheritdoc />
    public bool CanHandle(VehicleProfile? profile)
    {
        if (profile is null)
            return false;

        var rules = Manifest.Match ?? new OemMatchRules();

        if (rules.Makes is { Count: > 0 })
        {
            var make = profile.Make?.Trim();
            if (string.IsNullOrEmpty(make) ||
                !rules.Makes.Any(m => string.Equals(m?.Trim(), make, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        if (rules.YearMin is not null || rules.YearMax is not null)
        {
            if (profile.Year is not { } year)
                return false;
            if (rules.YearMin is { } min && year < min)
                return false;
            if (rules.YearMax is { } max && year > max)
                return false;
        }

        if (rules.Regions is { Count: > 0 })
        {
            if (profile.Region is not { } region || !rules.Regions.Contains(region))
                return false;
        }

        if (rules.Protocols is { Count: > 0 } && profile.Protocol is { } protocol && !rules.Protocols.Contains(protocol))
            return false;

        return true;
    }

    /// <inheritdoc />
    public async Task LoadAsync(VehicleProfile profile, IDiagnosticAdapter adapter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();

        var loaded = await Task.Run(() => _loader.Open(InstallPath), cancellationToken).ConfigureAwait(false);

        IReadOnlyList<string>? reported = null;
        if (adapter is { IsConnected: true })
        {
            try
            {
                var info = await adapter.GetVehicleInfoAsync(cancellationToken).ConfigureAwait(false);
                reported = info.Ecus.Select(e => e.Id).ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reported = null; // The package still helps with descriptions; ECU rules stay unevaluated.
            }
        }

        var packageEcuIds = loaded.Ecus.Select(e => e.Id).ToArray();
        var matched = reported is null
            ? Array.Empty<string>()
            : packageEcuIds.Where(id => reported.Contains(id, StringComparer.OrdinalIgnoreCase)).ToArray();

        bool? ecuRules = null;
        var wanted = Manifest.Match?.EcuIds;
        if (wanted is { Count: > 0 } && reported is not null)
            ecuRules = wanted.Any(id => reported.Contains(id, StringComparer.OrdinalIgnoreCase));

        var dtcs = new Dictionary<string, OemDtc>(loaded.Dtcs.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var dtc in loaded.Dtcs)
            dtcs[dtc.DisplayCode] = dtc;

        _session = new OemPackageSession
        {
            PackageId = Manifest.Id,
            PackageName = Manifest.Name,
            Version = Manifest.Version,
            Tier = Manifest.Tier,
            Profile = profile,
            IsSimulatedAdapter = adapter?.IsSimulated ?? false,
            Ecus = loaded.Ecus,
            Pids = loaded.Pids,
            Services = loaded.Services,
            Procedures = loaded.Procedures,
            Dtcs = dtcs,
            ReportedEcuIds = reported,
            MatchedEcuIds = matched,
            EcuRulesSatisfied = ecuRules,
        };
    }
}
