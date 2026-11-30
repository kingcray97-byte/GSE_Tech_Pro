using System.Globalization;
using GseTechPro.Core.Enums;

namespace GseTechPro.App.Services;

/// <summary>
/// The text shown in the Trouble Codes list when it is empty. Before any read it tells the technician
/// to connect; after a read that found nothing it says so, with the time, so "no codes" is never
/// confused with "not read yet". Pure logic (no UI).
/// </summary>
public static class DtcEmptyStateText
{
    public const string NotRead =
        "No DTCs loaded. Click 'Connect' above to read J1939, J1708, or OBD II trouble codes and enrich against dtc_library.";

    /// <param name="readAt">When the last successful read finished; <c>null</c> when nothing was read yet.</param>
    /// <param name="protocol">The protocol the read used.</param>
    /// <param name="culture">Formats the time; the current UI culture when <c>null</c>.</param>
    public static string For(DateTimeOffset? readAt, ProtocolType protocol, CultureInfo? culture = null)
    {
        if (readAt is null)
            return NotRead;

        var time = readAt.Value.ToString("T", culture ?? CultureInfo.CurrentCulture);
        var scope = protocol == ProtocolType.OBD2
            ? "No stored or pending OBD II trouble codes"
            : "No trouble codes";
        return $"{scope} reported (read at {time}). Click 'Read DTCs' to check again.";
    }
}
