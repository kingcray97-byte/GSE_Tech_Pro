using System.Globalization;

namespace GseTechPro.Core.Contracts;

/// <summary>
/// Turns the package's parameter defaults into request bytes. Shared by the app (simulator runs) and the device host
/// (real vehicles), so both build the same request. A value the package does not give is never filled in
/// (AGENTS.md rule 5).
/// </summary>
public static class OemParameterEncoder
{
    /// <summary>Encodes parameters from their package defaults (big-endian); null with a reason when one has no usable value.</summary>
    public static byte[]? Encode(IReadOnlyList<OemServiceParameter> parameters, out string? problem)
    {
        problem = null;
        var bytes = new List<byte>();
        foreach (var p in parameters)
        {
            if (string.IsNullOrWhiteSpace(p.Default))
            {
                problem = $"Needs a value for '{p.Name}', and the package gives no default. Entering values is not supported yet.";
                return null;
            }

            var text = p.Default.Trim();
            switch (p.Type)
            {
                case "enum" when TryParseNumber(text, out var v) && p.Choices.Count > 0 && p.Choices.All(c => c.Value != v):
                    problem = $"The default of '{p.Name}' is not one of its choices.";
                    return null;
                case "byte" or "enum" when TryParseNumber(text, out var v) && v <= 0xFF:
                    bytes.Add((byte)v);
                    break;
                case "uint16" when TryParseNumber(text, out var v) && v <= 0xFFFF:
                    bytes.Add((byte)(v >> 8));
                    bytes.Add((byte)v);
                    break;
                case "uint32" when TryParseNumber(text, out var v):
                    bytes.Add((byte)(v >> 24));
                    bytes.Add((byte)(v >> 16));
                    bytes.Add((byte)(v >> 8));
                    bytes.Add((byte)v);
                    break;
                case "bytes" when TryParseHex(text, out var raw):
                    bytes.AddRange(raw);
                    break;
                default:
                    problem = $"Cannot encode '{p.Name}' ({p.Type}) from '{text}'.";
                    return null;
            }
        }

        return bytes.ToArray();
    }

    public static bool TryParseHex(string? text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var clean = text.Replace(" ", "").Replace("-", "");
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean[2..];
        try
        {
            bytes = Convert.FromHexString(clean);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryParseNumber(string text, out uint value) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
}
