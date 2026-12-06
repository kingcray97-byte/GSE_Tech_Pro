using GseTechPro.Oem;

namespace GseTechPro.App.Services;

/// <summary>
/// Result of looking a DTC up in the active OEM package. <see cref="HasPackageText"/> is true only when the
/// package has a non-blank description for the code; otherwise <see cref="Note"/> says so and the caller keeps
/// the existing DTC library text. Text is never invented.
/// </summary>
public sealed record OemDtcTextResult
{
    public bool HasPackageText { get; init; }

    /// <summary>The package's description (only when <see cref="HasPackageText"/>).</summary>
    public string? Description { get; init; }

    public string? System { get; init; }

    public string? Severity { get; init; }

    /// <summary>"Package name vX.Y.Z (tier)", plus the package's own source citation when it has one.</summary>
    public string Citation { get; init; } = "";

    /// <summary>Quiet note for a code the package does not describe; null when the package had text.</summary>
    public string? Note { get; init; }
}

/// <summary>Small, UI-free hook that the DTC rows use to prefer package descriptions.</summary>
public static class OemDtcText
{
    /// <summary>Shown (quietly) next to a DTC when the active package has no description for it.</summary>
    public const string NoDescriptionNote = "no description in package";

    /// <summary>Added to the citation when another matching package words the code differently (module-dependent).</summary>
    public const string DifferentWordingNote = "worded differently in";

    /// <summary>"Allison … v1.2.0 (DTC only)".</summary>
    public static string PackageTag(OemPackageSession session) =>
        $"{session.PackageName} v{session.Version} ({session.TierBadge})";

    /// <summary>The tag, plus "+ N more" when companion packages also match the vehicle.</summary>
    public static string SessionLabel(OemPackageSession session) =>
        session.Companions.Count == 0 ? PackageTag(session) : $"{PackageTag(session)} + {session.Companions.Count} more";

    /// <summary>Returns null when there is no active package session.</summary>
    public static OemDtcTextResult? Resolve(OemPackageSession? session, string? code)
    {
        if (session is null)
            return null;

        var tag = PackageTag(session);
        var match = string.IsNullOrWhiteSpace(code) ? null : session.FindDtc(code);
        var dtc = match?.Dtc;
        if (match is null || dtc is null || string.IsNullOrWhiteSpace(dtc.Description))
        {
            return new OemDtcTextResult
            {
                HasPackageText = false,
                Citation = tag,
                Note = $"{NoDescriptionNote} {session.PackageName}",
            };
        }

        var sourceTag = PackageTag(match.Source);
        var citation = string.IsNullOrWhiteSpace(dtc.Source) ? sourceTag : $"{sourceTag} — {dtc.Source!.Trim()}";
        if (match.DifferingPackages.Count > 0)
            citation += $" · {DifferentWordingNote}: {string.Join(", ", match.DifferingPackages)}";

        return new OemDtcTextResult
        {
            HasPackageText = true,
            Description = dtc.Description!.Trim(),
            System = string.IsNullOrWhiteSpace(dtc.System) ? null : dtc.System!.Trim(),
            Severity = string.IsNullOrWhiteSpace(dtc.Severity) ? null : dtc.Severity!.Trim(),
            Citation = citation,
        };
    }
}
