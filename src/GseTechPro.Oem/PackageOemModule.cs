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

    /// <summary>Capabilities the package manifest declares (e.g. "actuator_test"); input to the UDS safety gate.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();

    /// <summary>Actuator tests / bi-directional controls (<c>actuators.json</c>); empty when the package has none.</summary>
    public IReadOnlyList<OemActuatorTest> Actuators { get; init; } = Array.Empty<OemActuatorTest>();

    /// <summary>Reset / relearn functions (<c>resets.json</c>); empty when the package has none.</summary>
    public IReadOnlyList<OemResetService> Resets { get; init; } = Array.Empty<OemResetService>();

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

    /// <summary>
    /// Other installed packages that also match the vehicle, in resolution order (priority, version, id).
    /// They only fill DTC text this package lacks (<see cref="FindDtc"/>); ECUs, PIDs and services come from
    /// this package alone. Empty when no other package matches.
    /// </summary>
    public IReadOnlyList<OemPackageSession> Companions { get; init; } = Array.Empty<OemPackageSession>();

    /// <summary>This package's DTC text for <paramref name="displayCode"/>, or null (never invented).</summary>
    public OemDtc? LookupDtc(string displayCode) =>
        Dtcs.TryGetValue(displayCode?.Trim() ?? "", out var dtc) ? dtc : null;

    /// <summary>
    /// DTC text across this package and its <see cref="Companions"/>: the first package, in resolution order,
    /// whose record for the code has a description wins; when none has one, the first record without text is
    /// returned. Packages whose description differs from the winner are listed, so a module-dependent wording
    /// is shown as such instead of hidden. Null when no package knows the code.
    /// </summary>
    public OemDtcMatch? FindDtc(string displayCode)
    {
        OemDtcMatch? bare = null;
        OemDtcMatch? described = null;
        var differing = new List<string>();
        foreach (var session in Companions.Prepend(this))
        {
            if (session.LookupDtc(displayCode) is not { } dtc)
                continue;
            var text = string.IsNullOrWhiteSpace(dtc.Description) ? null : dtc.Description.Trim();
            if (text is null)
            {
                bare ??= new OemDtcMatch(dtc, session, Array.Empty<string>());
                continue;
            }

            if (described is null)
                described = new OemDtcMatch(dtc, session, Array.Empty<string>());
            else if (!string.Equals(text, described.Dtc.Description!.Trim(), StringComparison.Ordinal) &&
                     !differing.Contains(session.PackageName, StringComparer.Ordinal))
                differing.Add(session.PackageName);
        }

        return described is null ? bare : described with { DifferingPackages = differing };
    }
}

/// <summary>
/// A DTC found by <see cref="OemPackageSession.FindDtc"/>: the record, the package session it came from, and
/// the names of other matching packages that word the same code differently (module-dependent text).
/// </summary>
public sealed record OemDtcMatch(OemDtc Dtc, OemPackageSession Source, IReadOnlyList<string> DifferingPackages);

/// <summary>
/// An <see cref="IOemModule"/> built from an installed package's manifest (ADR-015). Matching is driven
/// by the manifest's <see cref="OemMatchRules"/>; content is loaded lazily and off the calling thread
/// in <see cref="LoadAsync"/>, which re-verifies the package hashes.
/// <para>Match semantics (same strictness as the shared <see cref="IOemModule"/> rule): a constrained
/// dimension needs a known profile value — make, year (when a year bound exists) and region must be
/// present and match (the car regions stand in for each other when makes are listed). <b>Protocol is the exception:</b> manual selection leaves it unknown until the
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

    /// <summary>
    /// Domestic, Asian and European group car brands in the selector, but a VIN gives the place of assembly: a
    /// Toyota built in the USA reads as Domestic. So for a package that names its makes, any car region matches
    /// any other. Heavy duty always stays apart (Volvo trucks are not Volvo cars).
    /// </summary>
    private static bool RegionMatches(OemMatchRules rules, VehicleRegion region) =>
        rules.Regions.Contains(region) ||
        (region != VehicleRegion.HeavyDuty && rules.Makes is { Count: > 0 } && rules.Regions.Any(r => r != VehicleRegion.HeavyDuty));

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
            if (profile.Region is not { } region || !RegionMatches(rules, region))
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

        _session = await BuildSessionAsync(profile, adapter, reported, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the package and builds its session from an ECU report already read from the adapter (null = could
    /// not ask), so companion packages do not query the vehicle again. Does not change <see cref="Session"/>.
    /// </summary>
    internal async Task<OemPackageSession> BuildSessionAsync(
        VehicleProfile profile, IDiagnosticAdapter? adapter, IReadOnlyList<string>? reported, CancellationToken cancellationToken)
    {
        var loaded = await Task.Run(() => _loader.Open(InstallPath), cancellationToken).ConfigureAwait(false);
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

        return new OemPackageSession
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
            Capabilities = Manifest.Capabilities,
            Actuators = loaded.Actuators,
            Resets = loaded.Resets,
            Dtcs = dtcs,
            ReportedEcuIds = reported,
            MatchedEcuIds = matched,
            EcuRulesSatisfied = ecuRules,
        };
    }

    /// <summary>Adds companion sessions to the current session (used by <see cref="PackageOemModuleSet"/>).</summary>
    internal void AttachCompanions(IReadOnlyList<OemPackageSession> companions)
    {
        if (_session is { } session && companions.Count > 0)
            _session = session with { Companions = companions };
    }
}
