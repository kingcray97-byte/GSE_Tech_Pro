using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>The two SAE J1850 OBD-II physical layers.</summary>
public enum J1850Variant
{
    /// <summary>41.6 kbit/s pulse-width modulation (Ford, through about MY2004–2007).</summary>
    Pwm,

    /// <summary>10.4 kbit/s variable pulse width (GM, Chrysler).</summary>
    Vpw,
}

/// <summary>One OBD-II reply: the responding ECU's address and its J1979 payload (service byte first).</summary>
public readonly record struct Obd2Response(byte EcuAddress, byte[] Payload);

/// <summary>
/// Framing for OBD-II over SAE J1850, per SAE J1979 / ISO 15031-5: a 3-byte header
/// (priority/type, target, source) followed by the J1979 payload. The interface adds and checks
/// the CRC and in-frame response, so they never appear here.
/// </summary>
public static class J1850Obd
{
    /// <summary>Functional OBD request target address.</summary>
    public const byte RequestTarget = 0x6A;

    /// <summary>Functional OBD response target address (the address ECUs answer to).</summary>
    public const byte ResponseTarget = 0x6B;

    /// <summary>Off-board test equipment source address.</summary>
    public const byte ToolAddress = 0xF1;

    public const int HeaderLength = 3;

    /// <summary>The header's first byte: priority/type for a functional OBD request.</summary>
    public static byte RequestPriority(J1850Variant variant) => variant == J1850Variant.Pwm ? (byte)0x61 : (byte)0x68;

    /// <summary>Header + J1979 request, ready to transmit.</summary>
    public static byte[] BuildRequest(J1850Variant variant, ReadOnlySpan<byte> j1979Request)
    {
        var message = new byte[HeaderLength + j1979Request.Length];
        message[0] = RequestPriority(variant);
        message[1] = RequestTarget;
        message[2] = ToolAddress;
        j1979Request.CopyTo(message.AsSpan(HeaderLength));
        return message;
    }

    /// <summary>
    /// Parses a received J1850 frame. Returns false unless it is addressed to the OBD response
    /// target and carries at least a service byte.
    /// </summary>
    /// <param name="frame">Header + payload (CRC/IFR already removed).</param>
    public static bool TryParseResponse(ReadOnlySpan<byte> frame, out Obd2Response response)
    {
        response = default;
        if (frame.Length <= HeaderLength || frame[1] != ResponseTarget)
            return false;
        response = new Obd2Response(frame[2], frame[HeaderLength..].ToArray());
        return true;
    }

    /// <summary>True when <paramref name="payload"/> answers <paramref name="request"/> (positive or negative).</summary>
    public static bool Answers(ReadOnlySpan<byte> request, ReadOnlySpan<byte> payload)
    {
        if (request.Length == 0 || payload.Length == 0)
            return false;
        if (payload[0] == 0x7F)
            return payload.Length >= 2 && payload[1] == request[0];
        if (payload[0] != (byte)(request[0] | 0x40))
            return false;
        // Services with a PID echo it back ($01, $02, $09 ...); $03/$04/$07 do not.
        return request.Length < 2 || payload.Length < 2 || payload[1] == request[1];
    }

    /// <summary>
    /// Builds the VIN from mode $09 PID $02 replies. On J1850 the VIN arrives as several messages
    /// (<c>49 02 [seq] [4 bytes]</c>, the 17 characters padded to 20 with leading 0x00), which are
    /// joined in sequence order per ECU. A single CAN-style reply is decoded directly.
    /// </summary>
    public static string? DecodeVin(IEnumerable<Obd2Response> responses)
    {
        foreach (var ecu in responses.GroupBy(static r => r.EcuAddress))
        {
            var replies = ecu.Where(static r => r.Payload.Length >= 3 && r.Payload[0] == 0x49 && r.Payload[1] == 0x02).ToArray();
            foreach (var reply in replies)
            {
                if (Obd2Decoder.DecodeVin(reply.Payload) is { Length: VinText.VinLength } single && replies.Length == 1)
                    return single;
            }

            var joined = replies
                .GroupBy(static r => r.Payload[2])
                .OrderBy(static g => g.Key)
                .SelectMany(static g => g.First().Payload.Skip(3))
                .ToArray();
            if (VinText.Extract(joined) is { } vin)
                return vin;
        }
        return null;
    }

    /// <summary>
    /// Decodes mode $03 (stored) or $07 (pending) replies on J1850 and K-line. Each message is <c>43</c>
    /// (or <c>47</c>) plus up to three 2-byte DTCs with no count byte (unlike CAN); <c>00 00</c> pads
    /// unused slots.
    /// </summary>
    public static IReadOnlyList<DtcReadout> DecodeDtcs(IEnumerable<Obd2Response> responses, byte mode = Obd2Decoder.Mode03)
    {
        var responseService = Obd2Decoder.ResponseService(mode);
        var codes = new List<string>();
        foreach (var response in responses)
        {
            var p = response.Payload;
            if (p.Length < 3 || p[0] != responseService)
                continue;
            for (var i = 1; i + 1 < p.Length; i += 2)
            {
                if (p[i] == 0 && p[i + 1] == 0)
                    continue;
                var code = Obd2DtcCodec.Decode(p[i], p[i + 1]);
                if (!codes.Contains(code))
                    codes.Add(code);
            }
        }

        var status = Obd2Decoder.StatusForDtcMode(mode);
        return codes.Select(code => new DtcReadout
        {
            Code = code,
            Protocol = ProtocolType.OBD2,
            Spn = null,
            Fmi = null,
            Status = status,
            IsSimulated = false,
        }).ToArray();
    }
}
