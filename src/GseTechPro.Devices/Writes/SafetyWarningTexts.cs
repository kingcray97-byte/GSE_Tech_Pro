using System.Text.Json;

namespace GseTechPro.Devices.Writes;

/// <summary>
/// Resolves <c>safety_warning_refs</c> to their full text from the shipped <c>safety_warnings.json</c> (embedded).
/// A reference is a warning id ("sw-lockout-tagout") or a category ("hydraulic_pressure", meaning all of its warnings).
/// </summary>
public static class SafetyWarningTexts
{
    private sealed record Entry(string Id, string Category, string Text);

    private static readonly Lazy<IReadOnlyList<Entry>> All = new(() =>
    {
        using var stream = typeof(SafetyWarningTexts).Assembly.GetManifestResourceStream("GseTechPro.Devices.safety_warnings.json")
            ?? throw new InvalidOperationException("safety_warnings.json is not embedded.");
        return JsonSerializer.Deserialize<List<Entry>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });

    /// <summary>Text of every warning the references name, without repeats; empty when none is known.</summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<string> refs)
    {
        var wanted = refs.ToHashSet(StringComparer.Ordinal);
        return All.Value.Where(e => wanted.Contains(e.Id) || wanted.Contains(e.Category)).Select(e => e.Text).Distinct().ToList();
    }
}
