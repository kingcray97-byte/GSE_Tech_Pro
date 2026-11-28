using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GseTechPro.Core.Contracts;

/// <summary>
/// A strict three-part semantic version (<c>major.minor.patch</c>). Used for package versions and
/// the engine-API range in <see cref="OemPackageManifest"/> (ADR-015), where ordering and a stable
/// string form matter. This is deliberately <b>not</b> <see cref="System.Version"/> (which allows
/// four parts and revision semantics) and carries no pre-release/build metadata.
/// <para>Serializes as a plain JSON string (<c>"0.1.0"</c>) via
/// <see cref="SemanticVersionJsonConverter"/>.</para>
/// </summary>
public readonly record struct SemanticVersion : IComparable<SemanticVersion>
{
    /// <summary>Major version; breaking changes.</summary>
    public int Major { get; init; }

    /// <summary>Minor version; additive, compatible changes.</summary>
    public int Minor { get; init; }

    /// <summary>Patch version; compatible fixes.</summary>
    public int Patch { get; init; }

    /// <summary>Constructs a semantic version. Values are not range-checked (any non-negative integer is accepted).</summary>
    public SemanticVersion(int major, int minor, int patch)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
    }

    /// <summary>Parses <c>major.minor.patch</c>; a missing minor/patch defaults to 0. Throws on invalid input.</summary>
    public static SemanticVersion Parse(string? text)
    {
        if (!TryParse(text, out var version))
            throw new FormatException($"'{text}' is not a valid semantic version (major[.minor[.patch]]).");
        return version;
    }

    /// <summary>
    /// Parses <c>major.minor.patch</c>. Accepts 1–3 dot-separated non-negative integer parts (missing
    /// parts default to 0) and surrounding whitespace. Rejects pre-release/build metadata
    /// (<c>-</c> / <c>+</c>), signs, and non-numeric parts.
    /// </summary>
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var parts = text.Trim().Split('.');
        if (parts.Length is < 1 or > 3)
            return false;

        Span<int> numbers = stackalloc int[3];
        numbers.Fill(0);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0)
                return false;

            // Reject pre-release/build markers (e.g. "1.0.0-beta", "1.0.0+exp") and signs.
            foreach (var ch in part)
            {
                if (ch is < '0' or > '9')
                    return false;
            }

            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 0)
                return false;

            numbers[i] = n;
        }

        version = new SemanticVersion(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(SemanticVersion other)
    {
        var c = Major.CompareTo(other.Major);
        if (c != 0)
            return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    /// <summary>Round-trip string form: <c>major.minor.patch</c>.</summary>
    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// Inclusive <see cref="SemanticVersion"/> range. The engine API version a running build advertises
/// (over the host hello, ADR-007/015) must fall inside a package's range before the package is opened.
/// </summary>
public sealed record EngineApiRange
{
    /// <summary>Lowest supported engine API version (inclusive).</summary>
    public SemanticVersion Min { get; init; }

    /// <summary>Highest supported engine API version (inclusive).</summary>
    public SemanticVersion Max { get; init; }

    public EngineApiRange(SemanticVersion min, SemanticVersion max)
    {
        Min = min;
        Max = max;
    }

    /// <summary>True when <paramref name="engineVersion"/> is within [<see cref="Min"/>, <see cref="Max"/>].</summary>
    public bool Contains(SemanticVersion engineVersion) => engineVersion >= Min && engineVersion <= Max;
}

/// <summary>Reads/writes a <see cref="SemanticVersion"/> as a JSON string (<c>"0.1.0"</c>).</summary>
public sealed class SemanticVersionJsonConverter : JsonConverter<SemanticVersion>
{
    /// <inheritdoc />
    public override SemanticVersion Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("A semantic version must be a JSON string.");

        var text = reader.GetString();
        if (SemanticVersion.TryParse(text, out var version))
            return version;

        throw new JsonException($"'{text}' is not a valid semantic version.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, SemanticVersion value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
