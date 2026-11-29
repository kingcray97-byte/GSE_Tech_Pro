using CommunityToolkit.Mvvm.ComponentModel;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem;

namespace GseTechPro.App.ViewModels;

// OEM package manager (ADR-015, Phase 11 package-manager screen). Pure view models: everything here is built from
// the store's list, a validated package or an opened package, so it is unit-testable without a window. Nothing is
// invented: a field the package does not carry is shown as "not in this package" (AGENTS.md rule 5).

/// <summary>What the package manager shows for one installed (or removed) package.</summary>
public sealed class OemPackageDetailsViewModel
{
    /// <summary>How many code / parameter matches one search lists.</summary>
    public const int MaxSearchResults = 100;

    private readonly OemLoadedPackage _package;

    private OemPackageDetailsViewModel(OemPackageInfo info, OemLoadedPackage package)
    {
        _package = package;
        var manifest = package.Manifest;
        var dtcs = package.Dtcs;
        var pids = package.Pids;

        Id = info.Id;
        Name = string.IsNullOrWhiteSpace(manifest.Name) ? info.Id : manifest.Name;
        VersionText = $"v{info.Version}";
        IsActive = info.IsActive;
        StatusText = info.IsActive
            ? "Active: used for matching vehicles"
            : "Removed: not used. Roll back restores this version.";
        PreviousText = info.IsActive && !string.IsNullOrWhiteSpace(info.PreviousVersion)
            ? $"v{info.PreviousVersion} is kept for roll back."
            : info.IsActive ? "No earlier version is kept." : "";
        TierBadge = OemTiers.Badge(manifest.Tier);
        TierText = TierExplanation(manifest.Tier);
        CoverageNote = string.IsNullOrWhiteSpace(manifest.CoverageNote)
            ? "The package has no coverage note."
            : manifest.CoverageNote.Trim();
        SourceText = string.IsNullOrWhiteSpace(manifest.Source)
            ? "Not recorded in the package."
            : manifest.Source.Trim();

        MakesText = manifest.Match.Makes.Count == 0 ? "Any make" : string.Join(", ", manifest.Match.Makes);
        YearsText = YearRange(manifest.Match.YearMin, manifest.Match.YearMax);
        RegionsText = manifest.Match.Regions.Count == 0 ? "Any region" : string.Join(", ", manifest.Match.Regions.Select(RegionName));
        ProtocolsText = manifest.Match.Protocols.Count == 0 ? "Any protocol" : string.Join(", ", manifest.Match.Protocols);
        EcuMatchText = manifest.Match.EcuIds.Count == 0 ? "Any controller" : string.Join(", ", manifest.Match.EcuIds);
        MatchesEveryVehicle = manifest.Match.Makes.Count == 0 && manifest.Match.YearMin is null &&
                              manifest.Match.YearMax is null && manifest.Match.Regions.Count == 0 &&
                              manifest.Match.Protocols.Count == 0 && manifest.Match.EcuIds.Count == 0;
        CapabilitiesText = manifest.Capabilities.Count == 0 ? "None declared" : string.Join(", ", manifest.Capabilities);
        PriorityText = manifest.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture);
        EngineApiText = $"{manifest.EngineApiMin} to {manifest.EngineApiMax}";
        InstallPath = info.InstallPath;

        DtcCount = dtcs.Count;
        DescribedDtcCount = dtcs.Count(d => !string.IsNullOrWhiteSpace(d.Description));
        PidCount = pids.Count;
        PidsWithUnitCount = pids.Count(p => !string.IsNullOrWhiteSpace(p.Unit));

        var contents = new List<string>
        {
            DtcCount == 0
                ? "Trouble codes: none"
                : $"Trouble codes: {DtcCount:N0} ({Described(DescribedDtcCount, DtcCount)})",
            PidCount == 0
                ? "Parameters (PIDs): none"
                : $"Parameters (PIDs): {PidCount:N0} ({PidsWithUnitCount:N0} with a unit)",
            $"Controllers (ECUs): {package.Ecus.Count:N0}",
            $"Vehicles: {package.Vehicles.Count:N0}",
            $"Procedures: {package.Procedures.Count:N0}",
        };
        ContentLines = contents;
    }

    public string Id { get; }
    public string Name { get; }
    public string VersionText { get; }
    public string Title => $"{Name} {VersionText}";
    public bool IsActive { get; }
    public string StatusText { get; }
    public string PreviousText { get; }
    public bool HasPreviousText => PreviousText.Length > 0;
    public string TierBadge { get; }
    public string TierText { get; }
    public string CoverageNote { get; }
    public string SourceText { get; }
    public string MakesText { get; }
    public string YearsText { get; }
    public string RegionsText { get; }
    public string ProtocolsText { get; }
    public string EcuMatchText { get; }

    /// <summary>True when the match rules are all empty: the package is offered for every vehicle.</summary>
    public bool MatchesEveryVehicle { get; }

    public string CapabilitiesText { get; }
    public string PriorityText { get; }
    public string EngineApiText { get; }
    public string InstallPath { get; }
    public int DtcCount { get; }
    public int DescribedDtcCount { get; }
    public int PidCount { get; }
    public int PidsWithUnitCount { get; }

    /// <summary>One line per content file: counts only, as read from the package.</summary>
    public IReadOnlyList<string> ContentLines { get; }

    /// <summary>Builds the details from the store entry and the opened (hash-checked) package.</summary>
    public static OemPackageDetailsViewModel Build(OemPackageInfo info, OemLoadedPackage package)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(package);
        return new OemPackageDetailsViewModel(info, package);
    }

    /// <summary>
    /// Searches this package's trouble codes (or parameters) by code / id, description, name, system and unit.
    /// Every word must appear; exact code matches come first. Returns at most <see cref="MaxSearchResults"/> rows.
    /// </summary>
    public IReadOnlyList<OemCodeHitViewModel> Search(string? query, bool parameters, out int totalMatches)
    {
        totalMatches = 0;
        var words = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return Array.Empty<OemCodeHitViewModel>();

        var trimmed = query!.Trim();
        static bool HasAll(string[] words, params string?[] fields) =>
            words.All(w => fields.Any(f => f is not null && f.Contains(w, StringComparison.OrdinalIgnoreCase)));

        List<OemCodeHitViewModel> hits;
        if (parameters)
        {
            hits = _package.Pids
                .Where(p => HasAll(words, p.Id, p.Name, p.Description, p.Unit))
                .OrderBy(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                .Select(OemCodeHitViewModel.FromPid)
                .ToList();
        }
        else
        {
            hits = _package.Dtcs
                .Where(d => HasAll(words, d.DisplayCode, d.NumericCode, d.Description, d.System))
                .OrderBy(d => string.Equals(d.DisplayCode, trimmed, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(d.NumericCode, trimmed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(d => d.DisplayCode, StringComparer.OrdinalIgnoreCase)
                .Select(OemCodeHitViewModel.FromDtc)
                .ToList();
        }

        totalMatches = hits.Count;
        return hits.Count > MaxSearchResults ? hits.Take(MaxSearchResults).ToList() : hits;
    }

    /// <summary>What a tier means (ADR-015 §4), in words for the technician.</summary>
    public static string TierExplanation(int tier) => tier switch
    {
        (int)OemPackageTier.DescriptionsOnly =>
            "Tier 0: trouble codes, with descriptions only where the package has them. No live data or procedures.",
        (int)OemPackageTier.PidNames =>
            "Tier 1: trouble codes plus parameter names and units. No live-data requests or procedures.",
        (int)OemPackageTier.Addressing =>
            "Tier 2: adds controller addressing and live-data requests. No procedures.",
        (int)OemPackageTier.Procedures =>
            "Tier 3: adds procedures and service templates. Anything that changes the vehicle still needs your confirmation.",
        _ => $"Tier {tier}: not a tier this app knows.",
    };

    private static string Described(int described, int total) =>
        described == 0 ? "no descriptions in this package"
        : described == total ? "all with a description"
        : $"{described:N0} with a description";

    private static string YearRange(int? min, int? max) => (min, max) switch
    {
        (null, null) => "Any year",
        ({ } a, null) => $"{a} and later",
        (null, { } b) => $"Up to {b}",
        ({ } a, { } b) when a == b => $"{a}",
        ({ } a, { } b) => $"{a} to {b}",
    };

    private static string RegionName(VehicleRegion region) => region switch
    {
        VehicleRegion.HeavyDuty => "Heavy duty",
        _ => region.ToString(),
    };
}

/// <summary>One trouble code or parameter in the package manager's search results.</summary>
public sealed class OemCodeHitViewModel
{
    private OemCodeHitViewModel(string code, string text, bool hasText, string detail)
    {
        Code = code;
        Text = text;
        HasText = hasText;
        Detail = detail;
    }

    public string Code { get; }

    /// <summary>The package's description / name, or a plain "not in this package" note (never invented).</summary>
    public string Text { get; }

    public bool HasText { get; }

    /// <summary>Numeric code, system, SPN/FMI or unit, when the package has them; otherwise empty.</summary>
    public string Detail { get; }

    public bool HasDetail => Detail.Length > 0;

    public static OemCodeHitViewModel FromDtc(OemDtc dtc)
    {
        var hasText = !string.IsNullOrWhiteSpace(dtc.Description);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(dtc.NumericCode) &&
            !string.Equals(dtc.NumericCode, dtc.DisplayCode, StringComparison.OrdinalIgnoreCase))
            parts.Add($"Code {dtc.NumericCode}");
        if (!string.IsNullOrWhiteSpace(dtc.System))
            parts.Add(dtc.System!);
        if (dtc.Spn is { } spn)
            parts.Add(dtc.Fmi is { } fmi ? $"SPN {spn} FMI {fmi}" : $"SPN {spn}");
        if (!string.IsNullOrWhiteSpace(dtc.Severity))
            parts.Add(dtc.Severity!);
        return new OemCodeHitViewModel(
            dtc.DisplayCode,
            hasText ? dtc.Description!.Trim() : "No description in this package.",
            hasText,
            string.Join(" · ", parts));
    }

    public static OemCodeHitViewModel FromPid(OemPid pid)
    {
        var name = !string.IsNullOrWhiteSpace(pid.Name) ? pid.Name!.Trim()
            : !string.IsNullOrWhiteSpace(pid.Description) ? pid.Description!.Trim()
            : null;
        var detail = string.IsNullOrWhiteSpace(pid.Unit) ? "No unit in this package" : $"Unit: {pid.Unit}";
        return new OemCodeHitViewModel(pid.Id, name ?? "No name in this package.", name is not null, detail);
    }
}

/// <summary>What installing a checked file would do, compared with the packages already on the tablet.</summary>
public enum OemInstallAction
{
    /// <summary>The file failed its checks; it cannot be installed.</summary>
    Invalid,

    /// <summary>No version of this package is on the tablet.</summary>
    New,

    /// <summary>Newer than the active version; the active one is kept for roll back.</summary>
    Upgrade,

    /// <summary>The package was removed; this installs it again.</summary>
    Restore,

    /// <summary>The same version is already active (installing is a no-op).</summary>
    AlreadyInstalled,

    /// <summary>Older than the active version; installed only when older versions are allowed.</summary>
    Downgrade,

    /// <summary>Another file in the same check has a newer version of this package.</summary>
    Superseded,
}

/// <summary>One file in the package manager's install check: the package it holds, what installing it would do, and why not.</summary>
public sealed partial class OemInstallCandidateViewModel : ObservableObject
{
    /// <summary>How many problems one file lists before it says "and N more".</summary>
    public const int MaxShownProblems = 5;

    private bool _allowDowngrade;

    public OemInstallCandidateViewModel(
        string path,
        OemPackageManifest? manifest,
        OemInstallAction action,
        string actionText,
        IReadOnlyList<string> errors,
        IReadOnlyList<string> warnings)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        Manifest = manifest;
        Action = action;
        ActionText = actionText;
        Errors = Clip(errors);
        Warnings = Clip(warnings);
        _isSelected = action is OemInstallAction.New or OemInstallAction.Upgrade or OemInstallAction.Restore;
    }

    public string Path { get; }
    public string FileName { get; }
    public OemPackageManifest? Manifest { get; }
    public string? PackageId => Manifest?.Id;
    public OemInstallAction Action { get; }

    /// <summary>"New package", "Upgrade from v0.1.0", "Already installed", …</summary>
    public string ActionText { get; }

    public string Title => Manifest is null
        ? FileName
        : $"{(string.IsNullOrWhiteSpace(Manifest.Name) ? Manifest.Id : Manifest.Name)} v{Manifest.Version}";

    public string TierBadge => Manifest is null ? "" : OemTiers.Badge(Manifest.Tier);
    public bool HasTierBadge => TierBadge.Length > 0;
    public IReadOnlyList<string> Errors { get; }
    public IReadOnlyList<string> Warnings { get; }
    public bool HasErrors => Errors.Count > 0;
    public bool HasWarnings => Warnings.Count > 0;
    public bool IsDowngrade => Action == OemInstallAction.Downgrade;

    /// <summary>Ticked for install. Only a file that <see cref="CanSelect"/> can stay ticked.</summary>
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>The technician can tick this file (a downgrade only once older versions are allowed).</summary>
    public bool CanSelect => Action is OemInstallAction.New or OemInstallAction.Upgrade or OemInstallAction.Restore ||
                             (Action == OemInstallAction.Downgrade && _allowDowngrade);

    /// <summary>True when this file is ticked and may be installed now.</summary>
    public bool WillInstall => IsSelected && CanSelect;

    /// <summary>Set after an install attempt: "Installed", or why it was not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string _resultText = "";

    public bool HasResult => ResultText.Length > 0;

    /// <summary>Follows the page's "Allow older versions" switch.</summary>
    public void SetAllowDowngrade(bool allow)
    {
        if (_allowDowngrade == allow)
            return;
        _allowDowngrade = allow;
        if (!CanSelect && IsSelected)
            IsSelected = false;
        OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(WillInstall));
    }

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(WillInstall));

    private static IReadOnlyList<string> Clip(IReadOnlyList<string> items)
    {
        if (items.Count <= MaxShownProblems)
            return items;
        var list = items.Take(MaxShownProblems).ToList();
        list.Add($"…and {items.Count - MaxShownProblems} more.");
        return list;
    }
}

/// <summary>Decides what installing each checked file would do (pure: no file or store access).</summary>
public static class OemInstallPlanner
{
    /// <summary>
    /// Classifies each checked file against the installed packages. When several valid files hold the same
    /// package, only the newest is offered; the others are marked <see cref="OemInstallAction.Superseded"/>.
    /// </summary>
    public static IReadOnlyList<OemInstallCandidateViewModel> Plan(
        IEnumerable<(string Path, OemValidationReport Report)> checkedFiles,
        IReadOnlyList<OemPackageInfo> installed)
    {
        var files = checkedFiles.ToList();
        var newestById = files
            .Where(f => f.Report.Result.IsValid && f.Report.Result.Manifest is not null)
            .GroupBy(f => f.Report.Result.Manifest!.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(f => f.Report.Result.Manifest!.Version), StringComparer.Ordinal);
        var offered = new HashSet<string>(StringComparer.Ordinal);

        var result = new List<OemInstallCandidateViewModel>();
        foreach (var (path, report) in files)
        {
            var manifest = report.Result.Manifest;
            if (!report.Result.IsValid || manifest is null)
            {
                var errors = report.Result.Errors.Count > 0
                    ? report.Result.Errors
                    : new[] { "The file is not a valid OEM package." };
                result.Add(new OemInstallCandidateViewModel(path, manifest, OemInstallAction.Invalid,
                    "Cannot be installed", errors, report.Warnings));
                continue;
            }

            if (manifest.Version != newestById[manifest.Id] || !offered.Add(manifest.Id))
            {
                result.Add(new OemInstallCandidateViewModel(path, manifest, OemInstallAction.Superseded,
                    $"Skipped: a newer or identical file for this package is in the list (v{newestById[manifest.Id]})",
                    Array.Empty<string>(), report.Warnings));
                continue;
            }

            var (action, text) = Classify(manifest, installed);
            result.Add(new OemInstallCandidateViewModel(path, manifest, action, text, Array.Empty<string>(), report.Warnings));
        }

        return result;
    }

    /// <summary>What installing <paramref name="manifest"/> would do, given the installed packages.</summary>
    public static (OemInstallAction Action, string Text) Classify(OemPackageManifest manifest, IReadOnlyList<OemPackageInfo> installed)
    {
        var active = installed.FirstOrDefault(i => i.IsActive && i.Id == manifest.Id);
        if (active is not null)
        {
            if (manifest.Version == active.Version)
                return (OemInstallAction.AlreadyInstalled, "Already installed and in use");
            if (manifest.Version > active.Version)
                return (OemInstallAction.Upgrade, $"Upgrade from v{active.Version} (v{active.Version} is kept for roll back)");
            return (OemInstallAction.Downgrade, $"Older than v{active.Version}, which is in use");
        }

        var removed = installed.FirstOrDefault(i => !i.IsActive && i.Id == manifest.Id);
        return removed is null
            ? (OemInstallAction.New, "New package")
            : (OemInstallAction.Restore, $"Installs again (v{removed.Version} was removed)");
    }
}
