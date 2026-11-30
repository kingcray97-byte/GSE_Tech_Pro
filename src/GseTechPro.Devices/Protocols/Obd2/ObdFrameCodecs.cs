namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// Header framing for one non-CAN OBD-II protocol (SAE J1979 / ISO 15031-5). The interface adds and
/// checks the checksum/CRC, so frames here are header + J1979 payload only. The J1979 messages
/// themselves (VIN in five parts, three DTCs per mode $03 reply) are the same on every non-CAN
/// protocol, so <see cref="J1850Obd.DecodeVin"/> and <see cref="J1850Obd.DecodeDtcs"/> serve all of them.
/// </summary>
public interface IObdFrameCodec
{
    /// <summary>Protocol name for logs and messages, e.g. "ISO 9141-2".</summary>
    string Name { get; }

    /// <summary>Header + J1979 request, ready to transmit (functional OBD addressing).</summary>
    byte[] BuildRequest(ReadOnlySpan<byte> j1979Request);

    /// <summary>Parses a received frame addressed to the tool; false for anything else.</summary>
    bool TryParseResponse(ReadOnlySpan<byte> frame, out Obd2Response response);
}

/// <summary>
/// The 3-byte header (priority/type, target, source) shared by SAE J1850 PWM, J1850 VPW and
/// ISO 9141-2: requests go to functional target 0x6A from the tool (0xF1); replies come to 0x6B.
/// </summary>
public sealed class ThreeByteHeaderCodec : IObdFrameCodec
{
    public static readonly ThreeByteHeaderCodec J1850Pwm = new("J1850 PWM", 0x61);
    public static readonly ThreeByteHeaderCodec J1850Vpw = new("J1850 VPW", 0x68);

    /// <summary>ISO 9141-2 uses the same header bytes as J1850 VPW (ISO 9141-2 / SAE J1979).</summary>
    public static readonly ThreeByteHeaderCodec Iso9141 = new("ISO 9141-2", 0x68);

    private readonly byte _priority;

    private ThreeByteHeaderCodec(string name, byte priority)
    {
        Name = name;
        _priority = priority;
    }

    public string Name { get; }

    public byte[] BuildRequest(ReadOnlySpan<byte> j1979Request)
    {
        var message = new byte[J1850Obd.HeaderLength + j1979Request.Length];
        message[0] = _priority;
        message[1] = J1850Obd.RequestTarget;
        message[2] = J1850Obd.ToolAddress;
        j1979Request.CopyTo(message.AsSpan(J1850Obd.HeaderLength));
        return message;
    }

    public bool TryParseResponse(ReadOnlySpan<byte> frame, out Obd2Response response) =>
        J1850Obd.TryParseResponse(frame, out response);
}

/// <summary>
/// ISO 14230-4 (KWP2000 for OBD) framing. The format byte carries the addressing mode in its top
/// two bits and the data length in its low six; a length of 0 means a separate length byte follows
/// the addresses. OBD requests use functional addressing: <c>C0|len 33 F1 [data]</c>. Replies are
/// physically addressed to the tool: <c>80|len F1 [ECU] [data]</c>.
/// </summary>
public sealed class Kwp2000Codec : IObdFrameCodec
{
    public static readonly Kwp2000Codec Instance = new();

    /// <summary>Functional OBD target address for KWP2000 requests (ISO 14230-4).</summary>
    public const byte FunctionalTarget = 0x33;

    /// <summary>StartCommunication service id, and its positive reply.</summary>
    public const byte StartCommunication = 0x81;
    public const byte StartCommunicationAccepted = 0xC1;

    private const int MaxLengthInFormatByte = 0x3F;

    private Kwp2000Codec()
    {
    }

    public string Name => "ISO 14230-4 (KWP2000)";

    public byte[] BuildRequest(ReadOnlySpan<byte> j1979Request)
    {
        if (j1979Request.Length is 0 or > MaxLengthInFormatByte)
            throw new ArgumentOutOfRangeException(nameof(j1979Request), j1979Request.Length, "A KWP2000 OBD request carries 1–63 data bytes.");

        var message = new byte[3 + j1979Request.Length];
        message[0] = (byte)(0xC0 | j1979Request.Length); // functional addressing + length
        message[1] = FunctionalTarget;
        message[2] = J1850Obd.ToolAddress;
        j1979Request.CopyTo(message.AsSpan(3));
        return message;
    }

    public bool TryParseResponse(ReadOnlySpan<byte> frame, out Obd2Response response)
    {
        response = default;
        if (frame.Length < 4)
            return false;

        var format = frame[0];
        if ((format & 0xC0) == 0)
            return false; // no address bytes: not an OBD reply
        if (frame[1] != J1850Obd.ToolAddress)
            return false;

        var length = format & MaxLengthInFormatByte;
        var start = 3;
        if (length == 0)
        {
            length = frame[3];
            start = 4;
        }

        if (length == 0 || frame.Length < start + length)
            return false;

        response = new Obd2Response(frame[2], frame.Slice(start, length).ToArray());
        return true;
    }

    /// <summary>The StartCommunication request sent with a fast init: <c>C1 33 F1 81</c>.</summary>
    public static byte[] BuildStartCommunication() => Instance.BuildRequest(new[] { StartCommunication });

    /// <summary>True when <paramref name="frame"/> is a positive StartCommunication reply.</summary>
    public static bool IsStartCommunicationAccepted(ReadOnlySpan<byte> frame) =>
        Instance.TryParseResponse(frame, out var reply) && reply.Payload[0] == StartCommunicationAccepted;
}

/// <summary>Which K-line protocol a vehicle declared during its 5-baud wake-up.</summary>
public enum KLineProtocol
{
    None,
    Iso9141,
    Kwp2000,
}

/// <summary>
/// Reads the two key bytes a vehicle sends after a 5-baud init at address 0x33. ISO 9141-2 sends
/// <c>08 08</c> or <c>94 94</c>; ISO 14230-4 (KWP2000) sends key byte 2 = <c>8F</c>.
/// </summary>
public static class KLineKeyBytes
{
    public static KLineProtocol Classify(ReadOnlySpan<byte> keyBytes)
    {
        if (keyBytes.Length < 2)
            return KLineProtocol.None;
        if (keyBytes[1] == 0x8F)
            return KLineProtocol.Kwp2000;
        if (keyBytes[0] == keyBytes[1] && keyBytes[0] is 0x08 or 0x94)
            return KLineProtocol.Iso9141;
        return KLineProtocol.None;
    }
}
