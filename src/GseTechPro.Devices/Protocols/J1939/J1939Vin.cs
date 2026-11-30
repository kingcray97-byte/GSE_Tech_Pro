namespace GseTechPro.Devices.Protocols.J1939;

/// <summary>
/// Decodes the J1939-71 Vehicle Identification message (PGN 65260, SPN 237): the VIN as ASCII,
/// terminated by the '*' delimiter. Usually sent as a BAM multi-packet message because the
/// payload is longer than 8 bytes.
/// </summary>
public static class J1939Vin
{
    /// <summary>Returns the VIN in a PGN 65260 payload, or null when it holds no 17-character VIN.</summary>
    public static string? Decode(ReadOnlySpan<byte> payload)
    {
        var end = payload.IndexOf((byte)'*');
        return VinText.Extract(end >= 0 ? payload[..end] : payload);
    }
}
