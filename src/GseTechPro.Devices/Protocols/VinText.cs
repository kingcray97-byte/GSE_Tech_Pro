namespace GseTechPro.Devices.Protocols;

/// <summary>
/// Pulls a VIN out of the raw ASCII bytes a vehicle reports. Shared by the OBD-II mode $09 and
/// J1939 PGN 65260 decoders. A VIN is 17 characters from 0-9 and A-Z, never I, O or Q
/// (ISO 3779). Vehicles pad the field with 0x00, spaces or a count byte, so everything that
/// cannot be part of a VIN is dropped and the last 17 VIN characters are kept.
/// </summary>
public static class VinText
{
    public const int VinLength = 17;

    /// <summary>Returns the VIN found in <paramref name="bytes"/>, or null when there are fewer than 17 VIN characters.</summary>
    public static string? Extract(ReadOnlySpan<byte> bytes)
    {
        Span<char> chars = stackalloc char[bytes.Length];
        var count = 0;
        foreach (var b in bytes)
        {
            var c = char.ToUpperInvariant((char)b);
            if (IsVinChar(c))
                chars[count++] = c;
        }

        return count < VinLength ? null : new string(chars.Slice(count - VinLength, VinLength));
    }

    private static bool IsVinChar(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') && c is not ('I' or 'O' or 'Q');
}
