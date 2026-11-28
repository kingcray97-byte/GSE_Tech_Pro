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

    /// <summary>"Allison … v1.2.0 (DTC only)".</summary>
    public static string PackageTag(OemPackageSession session) =>
        $"{session.PackageName} v{session.Version} ({session.TierBadge})";

    /// <summary>Returns null when there is no active package session.</summary>
    public static OemDtcTextResult? Resolve(OemPackageSession? session, string? code)
    {
        if (session is null)
            return null;

        var tag = PackageTag(session);
        var dtc = string.IsNullOrWhiteSpace(code) ? null : session.LookupDtc(code);
        if (dtc is null || string.IsNullOrWhiteSpace(dtc.Description))
        {
            return new OemDtcTextResult
            {
                HasPackageText = false,
                Citation = tag,
                Note = $"{NoDescriptionNote} {session.PackageName}",
            };
        }

        return new OemDtcTextResult
        {
            HasPackageText = true,
            Description = dtc.Description!.Trim(),
            System = string.IsNullOrWhiteSpace(dtc.System) ? null : dtc.System!.Trim(),
            Severity = string.IsNullOrWhiteSpace(dtc.Severity) ? null : dtc.Severity!.Trim(),
            Citation = string.IsNullOrWhiteSpace(dtc.Source) ? tag : $"{tag} — {dtc.Source!.Trim()}",
        };
    }
}
