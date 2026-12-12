using System.Globalization;
using GseTechPro.Core.Contracts;
using GseTechPro.Oem;

namespace GseTechPro.App.ViewModels;

/// <summary>One special OEM test listed under a module on the Onboard Test page (HD and VCI tools).</summary>
public sealed record OnboardTestRow(
    string Id,
    string Name,
    string KindText,
    string Description,
    string PreconditionsText,
    string SourceText,
    string PackageName,
    string MatchNote)
{
    /// <summary>The actuator test this row describes, or null for a reset.</summary>
    public OemActuatorTest? Actuator { get; init; }

    /// <summary>The reset / relearn function this row describes, or null for an actuator test.</summary>
    public OemResetService? Reset { get; init; }

    /// <summary>The package the test came from (capabilities for the safety gate).</summary>
    public OemPackageSession? Package { get; init; }

    /// <summary>The package ECU the test belongs to (addressing), when the package lists it.</summary>
    public OemEcu? PackageEcu { get; init; }

    /// <summary>Safety warning references and preconditions from the package (shown before a start).</summary>
    public IReadOnlyList<string> Preconditions { get; init; } = Array.Empty<string>();

    /// <summary>Safety warning references from the package.</summary>
    public IReadOnlyList<string> SafetyWarningRefs { get; init; } = Array.Empty<string>();

    public Microsoft.UI.Xaml.Visibility PreconditionsVisibility =>
        string.IsNullOrWhiteSpace(PreconditionsText) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public Microsoft.UI.Xaml.Visibility MatchNoteVisibility =>
        string.IsNullOrWhiteSpace(MatchNote) ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>What a screen reader says for this row.</summary>
    public override string ToString() => $"{Name}, {KindText}";
}

/// <summary>A module the vehicle answered on the bus, shown as a button on the Onboard Test page.</summary>
public sealed record OnboardModuleButton(
    string Id,
    string Label,
    string SystemName,
    string Glyph,
    IReadOnlyList<OnboardTestRow> Tests)
{
    public string TestCountText => Tests.Count switch
    {
        0 => "No OEM tests",
        1 => "1 test",
        var n => $"{n} tests",
    };
}

/// <summary>
/// Builds the Onboard Test page: detected modules (what the adapter reported) and, per module, the actuator
/// tests and reset/relearn functions the installed OEM packages describe for it. A package ECU belongs to a
/// detected module when its id matches, its J1939 address matches ("SA 0x0B"), or — marked as such on each
/// test — both name the same system (engine, ABS, body, door …). Nothing is invented: a module with no
/// package data simply has no tests.
/// </summary>
public static class OemOnboardTestCatalog
{
    /// <summary>Generic system name used when a module's name says nothing recognisable.</summary>
    public const string OtherSystem = "Module";

    // Order matters: the first keyword set that matches wins ("transmission brake" is a transmission).
    private static readonly (string System, string Glyph, string[] Keywords)[] Systems =
    {
        ("Airbag", "\uE7BA", new[] { "airbag", "air bag", "srs", "restraint", "occupant" }),
        ("Aftertreatment", "\uE9CA", new[] { "aftertreatment", "after-treatment", "dpf", "scr", "def ", "dosing", "acm" }),
        ("Transmission", "\uE713", new[] { "transmission", "trans ", "tcm", "gearbox", "shift", "autoshift", "ultrashift", "allison" }),
        ("ABS / Brakes", "\uE7BA", new[] { "abs", "brake", "ebs", "stability", "esc", "traction" }),
        ("Engine", "\uE9F5", new[] { "engine", "ecm", "pcm" }),
        ("Door", "\uE8D7", new[] { "door", "liftgate", "tailgate", "window" }),
        ("Body", "\uE80F", new[] { "body", "bcm", "cab", "chassis module", "central" }),
        ("Instrument Cluster", "\uEC4A", new[] { "instrument", "cluster", "dash", "gauge", "ipc" }),
        ("HVAC", "\uE9CA", new[] { "hvac", "climate", "a/c", "heater", "air condition" }),
        ("Lighting", "\uE781", new[] { "light", "lamp" }),
        ("Steering", "\uE7AD", new[] { "steering", "eps" }),
        ("Suspension", "\uE7AD", new[] { "suspension", "ride height", "leveling", "levelling" }),
        ("Telematics", "\uE704", new[] { "telematic", "gateway", "radio", "infotainment" }),
        ("Hydraulics", "\uE945", new[] { "hydraulic", "lift", "boom", "deck" }),
    };

    /// <summary>The system a module name/description belongs to, and its Segoe Fluent glyph.</summary>
    public static (string System, string Glyph) Classify(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            var t = " " + text.ToLowerInvariant() + " ";
            foreach (var (system, glyph, keywords) in Systems)
            {
                if (keywords.Any(k => ContainsWord(t, k)))
                    return (system, glyph);
            }
        }

        return (OtherSystem, "\uE964");
    }

    /// <summary>Parses a J1939 address from an adapter ECU id such as "SA 0x0B"; null otherwise.</summary>
    public static byte? ParseSourceAddress(string? ecuId)
    {
        if (string.IsNullOrWhiteSpace(ecuId))
            return null;
        var id = ecuId.Trim();
        if (!id.StartsWith("SA", StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = id[2..].Trim();
        if (rest.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return byte.TryParse(rest[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        return byte.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : null;
    }

    /// <summary>
    /// One button per detected module (adapter order, duplicates removed), each with the tests the
    /// <paramref name="sessions"/> describe for it.
    /// </summary>
    public static IReadOnlyList<OnboardModuleButton> Build(
        IReadOnlyList<EcuInfo> detected, IEnumerable<OemPackageSession> sessions)
    {
        var sessionList = sessions.Where(s => s is not null).ToList();
        var buttons = new List<OnboardModuleButton>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ecu in detected)
        {
            if (string.IsNullOrWhiteSpace(ecu.Id) || !seen.Add(ecu.Id))
                continue;

            var label = string.IsNullOrWhiteSpace(ecu.Description) ? ecu.Id : $"{ecu.Description} ({ecu.Id})";
            var (system, glyph) = Classify(ecu.Description ?? ecu.Id);
            var tests = TestsFor(ecu, system, sessionList);
            buttons.Add(new OnboardModuleButton(ecu.Id, label, system, glyph, tests));
        }

        return buttons;
    }

    private static IReadOnlyList<OnboardTestRow> TestsFor(EcuInfo detected, string system, List<OemPackageSession> sessions)
    {
        var rows = new List<OnboardTestRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sa = ParseSourceAddress(detected.Id);

        foreach (var session in sessions)
        {
            // Package ECU id -> how it was matched (null note = matched by id/address).
            var matched = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkgEcu in session.Ecus)
            {
                if (string.Equals(pkgEcu.Id, detected.Id, StringComparison.OrdinalIgnoreCase) ||
                    (sa is { } address && (pkgEcu.SourceAddress == address || pkgEcu.TargetAddress == address)))
                {
                    matched[pkgEcu.Id] = null;
                }
                else if (system != OtherSystem &&
                         Classify($"{pkgEcu.Name} {pkgEcu.Description}").System == system &&
                         !matched.ContainsKey(pkgEcu.Id))
                {
                    matched[pkgEcu.Id] =
                        $"Matched by system ({system}): \"{pkgEcu.Name ?? pkgEcu.Id}\" in the package. Confirm this module supports the test.";
                }
            }

            if (matched.Count == 0)
                continue;

            foreach (var test in session.Actuators)
            {
                if (matched.TryGetValue(test.EcuId, out var note) && seen.Add($"{session.PackageId}\u001F{test.Id}"))
                {
                    rows.Add(Row(session, test.Id, test.Name, ActuatorKind(test), test.Description, test.Preconditions, test.Source, note) with
                    {
                        Actuator = test,
                        Package = session,
                        PackageEcu = EcuById(session, test.EcuId),
                        Preconditions = test.Preconditions,
                        SafetyWarningRefs = test.SafetyWarningRefs,
                    });
                }
            }

            foreach (var reset in session.Resets)
            {
                if (reset.EcuId is { } ecuId && matched.TryGetValue(ecuId, out var note) &&
                    seen.Add($"{session.PackageId}\u001F{reset.Id}"))
                {
                    rows.Add(Row(session, reset.Id, reset.Name, ResetKind(reset), reset.Description, reset.Preconditions, reset.Source, note) with
                    {
                        Reset = reset,
                        Package = session,
                        PackageEcu = EcuById(session, ecuId),
                        Preconditions = reset.Preconditions,
                        SafetyWarningRefs = reset.SafetyWarningRefs,
                    });
                }
            }
        }

        return rows;
    }

    private static OemEcu? EcuById(OemPackageSession session, string ecuId) =>
        session.Ecus.FirstOrDefault(e => string.Equals(e.Id, ecuId, StringComparison.OrdinalIgnoreCase));

    private static OnboardTestRow Row(
        OemPackageSession session, string id, string name, string kind, string? description,
        IReadOnlyList<string> preconditions, string? source, string? note) =>
        new(
            id,
            string.IsNullOrWhiteSpace(name) ? id : name,
            kind,
            description ?? "",
            preconditions.Count == 0 ? "" : string.Join(Environment.NewLine, preconditions.Select(p => "• " + p)),
            string.IsNullOrWhiteSpace(source) ? "Source: not recorded" : $"Source: {source}",
            $"{session.PackageName} v{session.Version}",
            note ?? "");

    /// <summary>"Actuator test (I/O control $2F) · security access" etc.</summary>
    public static string ActuatorKind(OemActuatorTest test)
    {
        var method = test.Method switch
        {
            "routine" => "Actuator test (routine control $31)",
            _ => "Actuator test (I/O control $2F)",
        };
        return method + Extras(test.RequiresSecurityAccess, test.MaxDurationSeconds);
    }

    /// <summary>"Reset / relearn (ECU reset $11)" etc.</summary>
    public static string ResetKind(OemResetService reset)
    {
        var method = reset.Method switch
        {
            "ecu_reset" => "ECU reset $11",
            "routine" => "routine control $31",
            "did_write" => "write data $2E",
            _ => "manual procedure",
        };
        var purpose = string.IsNullOrWhiteSpace(reset.Purpose) || reset.Purpose == "other"
            ? ""
            : $", {reset.Purpose.Replace('_', ' ')}";
        return $"Reset / relearn ({method}{purpose})" + Extras(reset.RequiresSecurityAccess, null);
    }

    private static string Extras(bool? security, int? maxSeconds)
    {
        var extras = "";
        if (security == true)
            extras += " · needs security access";
        if (maxSeconds is { } s)
            extras += $" · max {s} s";
        return extras;
    }

    private static bool ContainsWord(string haystack, string keyword)
    {
        var k = keyword.Trim();
        var index = 0;
        while ((index = haystack.IndexOf(k, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 ? ' ' : haystack[index - 1];
            var afterIndex = index + k.Length;
            var after = afterIndex >= haystack.Length ? ' ' : haystack[afterIndex];
            if (!char.IsLetterOrDigit(before) && !char.IsLetterOrDigit(after))
                return true;
            index = afterIndex;
        }

        return false;
    }
}
