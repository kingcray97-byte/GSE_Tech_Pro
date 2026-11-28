using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.App.ViewModels;

/// <summary>One line of the Settings › OEM packages list.</summary>
public sealed class OemPackageRowViewModel
{
    public OemPackageRowViewModel(OemPackageInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Id = info.Id;
        Name = string.IsNullOrWhiteSpace(info.Name) ? info.Id : info.Name;
        VersionText = $"v{info.Version}";
        TierBadge = OemTiers.Badge(info.Tier);
        IsActive = info.IsActive;

        if (info.IsActive)
        {
            StatusText = "Active";
            PreviousText = string.IsNullOrWhiteSpace(info.PreviousVersion)
                ? ""
                : $"Previous version kept: v{info.PreviousVersion}";
            CanRollback = !string.IsNullOrWhiteSpace(info.PreviousVersion);
            CanRemove = true;
        }
        else
        {
            StatusText = "Removed";
            PreviousText = $"{VersionText} is kept on this tablet; Roll back restores it.";
            CanRollback = true;
            CanRemove = false;
        }
    }

    public string Id { get; }
    public string Name { get; }
    public string VersionText { get; }

    /// <summary>Quality tier text ("DTC only", "PIDs", "Addressing", "Procedures").</summary>
    public string TierBadge { get; }

    public bool IsActive { get; }
    public string StatusText { get; }
    public string PreviousText { get; }
    public bool HasPreviousText => PreviousText.Length > 0;
    public bool CanRemove { get; }
    public bool CanRollback { get; }

    /// <summary>"Name v1.2.0" for messages.</summary>
    public string Title => $"{Name} {VersionText}";

    /// <summary>
    /// Rows to show for the store's list: every active package (its kept previous version is shown on that
    /// row, not as a second row), plus packages that were removed and can be restored.
    /// </summary>
    public static IReadOnlyList<OemPackageRowViewModel> Build(IEnumerable<OemPackageInfo> infos)
    {
        var all = infos.ToList();
        var activeIds = all.Where(i => i.IsActive).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        return all
            .Where(i => i.IsActive || !activeIds.Contains(i.Id))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new OemPackageRowViewModel(i))
            .ToList();
    }
}
