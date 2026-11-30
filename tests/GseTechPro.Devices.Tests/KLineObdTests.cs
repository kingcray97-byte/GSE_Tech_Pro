using System.Text;
using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// K-line OBD-II framing: ISO 9141-2 (3-byte header, same bytes as J1850 VPW) and ISO 14230-4
/// KWP2000 (format byte with addressing mode and length), plus the 5-baud key-byte check.
/// </summary>
public class KLineObdTests
{
    // ---- ISO 9141-2 ----

    [Fact]
    public void Iso9141_BuildRequest_UsesFunctionalHeader()
    {
        Assert.Equal(new byte[] { 0x68, 0x6A, 0xF1, 0x01, 0x00 }, ThreeByteHeaderCodec.Iso9141.BuildRequest(new byte[] { 0x01, 0x00 }));
    }

    [Fact]
    public void Iso9141_ParsesReplyToTool()
    {
        Assert.True(ThreeByteHeaderCodec.Iso9141.TryParseResponse(new byte[] { 0x48, 0x6B, 0x10, 0x41, 0x0C, 0x1A, 0xF8 }, out var reply));

        Assert.Equal(0x10, reply.EcuAddress);
        Assert.Equal(new byte[] { 0x41, 0x0C, 0x1A, 0xF8 }, reply.Payload);
    }

    // ---- ISO 14230-4 KWP2000 ----

    [Fact]
    public void Kwp_BuildRequest_PutsLengthInFormatByte()
    {
        Assert.Equal(new byte[] { 0xC2, 0x33, 0xF1, 0x01, 0x00 }, Kwp2000Codec.Instance.BuildRequest(new byte[] { 0x01, 0x00 }));
        Assert.Equal(new byte[] { 0xC1, 0x33, 0xF1, 0x03 }, Kwp2000Codec.Instance.BuildRequest(new byte[] { 0x03 }));
    }

    [Fact]
    public void Kwp_BuildRequest_RejectsEmptyOrTooLong()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Kwp2000Codec.Instance.BuildRequest(Array.Empty<byte>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => Kwp2000Codec.Instance.BuildRequest(new byte[64]));
    }

    [Fact]
    public void Kwp_ParsesReply_LengthInFormatByte()
    {
        // 86 F1 10 = physical reply to the tool from ECU 0x10, 6 data bytes.
        var frame = new byte[] { 0x86, 0xF1, 0x10, 0x41, 0x00, 0xBE, 0x1F, 0xA8, 0x13 };

        Assert.True(Kwp2000Codec.Instance.TryParseResponse(frame, out var reply));
        Assert.Equal(0x10, reply.EcuAddress);
        Assert.Equal(new byte[] { 0x41, 0x00, 0xBE, 0x1F, 0xA8, 0x13 }, reply.Payload);
    }

    [Fact]
    public void Kwp_ParsesReply_SeparateLengthByte()
    {
        var frame = new byte[] { 0x80, 0xF1, 0x11, 0x03, 0x41, 0x0D, 0x00 };

        Assert.True(Kwp2000Codec.Instance.TryParseResponse(frame, out var reply));
        Assert.Equal(0x11, reply.EcuAddress);
        Assert.Equal(new byte[] { 0x41, 0x0D, 0x00 }, reply.Payload);
    }

    [Fact]
    public void Kwp_RejectsOtherTargetsShortFramesAndNoAddress()
    {
        Assert.False(Kwp2000Codec.Instance.TryParseResponse(new byte[] { 0xC2, 0x33, 0xF1, 0x01, 0x00 }, out _)); // our own request
        Assert.False(Kwp2000Codec.Instance.TryParseResponse(new byte[] { 0x86, 0xF1, 0x10, 0x41 }, out _));     // truncated
        Assert.False(Kwp2000Codec.Instance.TryParseResponse(new byte[] { 0x02, 0x41, 0x00, 0x00 }, out _));     // no address bytes
    }

    [Fact]
    public void Kwp_StartCommunication_RequestAndPositiveReply()
    {
        Assert.Equal(new byte[] { 0xC1, 0x33, 0xF1, 0x81 }, Kwp2000Codec.BuildStartCommunication());
        Assert.True(Kwp2000Codec.IsStartCommunicationAccepted(new byte[] { 0x83, 0xF1, 0x10, 0xC1, 0xEF, 0x8F }));
        Assert.False(Kwp2000Codec.IsStartCommunicationAccepted(new byte[] { 0x83, 0xF1, 0x10, 0x7F, 0x81, 0x10 }));
    }

    [Fact]
    public void Kwp_VinAndDtcs_UseTheNonCanMessageLayout()
    {
        // KWP2000 OBD replies carry the same J1979 messages as J1850: five VIN parts, three DTCs per reply.
        var field = new byte[] { 0, 0, 0 }.Concat(Encoding.ASCII.GetBytes("WVWZZZ1JZ3W386752")).ToArray();
        var vinReplies = Enumerable.Range(0, 5)
            .Select(i => new byte[] { (byte)(0x87), 0xF1, 0x10, 0x49, 0x02, (byte)(i + 1) }.Concat(field.Skip(i * 4).Take(4)).ToArray())
            .Select(f => { Assert.True(Kwp2000Codec.Instance.TryParseResponse(f, out var r)); return r; })
            .ToArray();
        Assert.True(Kwp2000Codec.Instance.TryParseResponse(new byte[] { 0x87, 0xF1, 0x10, 0x43, 0x01, 0x71, 0x03, 0x00, 0x00, 0x00 }, out var dtcReply));

        Assert.Equal("WVWZZZ1JZ3W386752", J1850Obd.DecodeVin(vinReplies));
        Assert.Equal(new[] { "P0171", "P0300" }, J1850Obd.DecodeDtcs(new[] { dtcReply }).Select(d => d.Code));
    }

    // ---- 5-baud key bytes ----

    [Theory]
    [InlineData(0x08, 0x08, KLineProtocol.Iso9141)]
    [InlineData(0x94, 0x94, KLineProtocol.Iso9141)]
    [InlineData(0xE9, 0x8F, KLineProtocol.Kwp2000)]
    [InlineData(0x6B, 0x8F, KLineProtocol.Kwp2000)]
    [InlineData(0xEF, 0x8F, KLineProtocol.Kwp2000)]
    [InlineData(0x08, 0x94, KLineProtocol.None)]
    [InlineData(0x55, 0x55, KLineProtocol.None)]
    public void KeyBytes_Classify(byte kb1, byte kb2, KLineProtocol expected)
    {
        Assert.Equal(expected, KLineKeyBytes.Classify(new[] { kb1, kb2 }));
    }

    [Fact]
    public void KeyBytes_TooFew_IsNone()
    {
        Assert.Equal(KLineProtocol.None, KLineKeyBytes.Classify(new byte[] { 0x08 }));
    }
}
