using System.Text;
using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// OBD-II over SAE J1850 (SAE J1979 / ISO 15031-5 framing): request headers, reply parsing,
/// the multi-message VIN (mode $09 PID $02) and mode $03 DTCs without a count byte.
/// </summary>
public class J1850ObdTests
{
    [Fact]
    public void BuildRequest_Pwm_UsesFunctionalHeader()
    {
        var frame = J1850Obd.BuildRequest(J1850Variant.Pwm, new byte[] { 0x01, 0x00 });

        Assert.Equal(new byte[] { 0x61, 0x6A, 0xF1, 0x01, 0x00 }, frame);
    }

    [Fact]
    public void BuildRequest_Vpw_UsesFunctionalHeader()
    {
        var frame = J1850Obd.BuildRequest(J1850Variant.Vpw, new byte[] { 0x09, 0x02 });

        Assert.Equal(new byte[] { 0x68, 0x6A, 0xF1, 0x09, 0x02 }, frame);
    }

    [Fact]
    public void TryParseResponse_ReadsEcuAndPayload()
    {
        Assert.True(J1850Obd.TryParseResponse(new byte[] { 0x41, 0x6B, 0x10, 0x41, 0x00, 0xBE, 0x3E, 0xB8, 0x11 }, out var reply));

        Assert.Equal(0x10, reply.EcuAddress);
        Assert.Equal(new byte[] { 0x41, 0x00, 0xBE, 0x3E, 0xB8, 0x11 }, reply.Payload);
    }

    [Fact]
    public void TryParseResponse_RejectsOtherTargetsAndBareHeaders()
    {
        Assert.False(J1850Obd.TryParseResponse(new byte[] { 0x61, 0x6A, 0xF1, 0x01, 0x00 }, out _)); // our own request
        Assert.False(J1850Obd.TryParseResponse(new byte[] { 0x41, 0x6B, 0x10 }, out _));
    }

    [Fact]
    public void Answers_MatchesServiceAndPid()
    {
        var request = new byte[] { 0x01, 0x0C };

        Assert.True(J1850Obd.Answers(request, new byte[] { 0x41, 0x0C, 0x1A, 0xF8 }));
        Assert.False(J1850Obd.Answers(request, new byte[] { 0x41, 0x0D, 0x00 }));
        Assert.True(J1850Obd.Answers(request, new byte[] { 0x7F, 0x01, 0x12 }));
        Assert.True(J1850Obd.Answers(new byte[] { 0x03 }, new byte[] { 0x43, 0x01, 0x71, 0, 0, 0, 0 }));
    }

    [Fact]
    public void DecodeVin_JoinsFiveJ1850MessagesInSequence()
    {
        // 17 characters padded to 20 with three leading 0x00, split into 49 02 [seq] [4 bytes].
        var field = new byte[] { 0, 0, 0 }.Concat(Encoding.ASCII.GetBytes("1FTRX12W84NA12345")).ToArray();
        var replies = Enumerable.Range(0, 5)
            .Select(i => new Obd2Response(0x10, new byte[] { 0x49, 0x02, (byte)(i + 1) }.Concat(field.Skip(i * 4).Take(4)).ToArray()))
            .Reverse() // arrival order must not matter
            .ToArray();

        Assert.Equal("1FTRX12W84NA12345", J1850Obd.DecodeVin(replies));
    }

    [Fact]
    public void DecodeVin_SingleCanReply()
    {
        var payload = new byte[] { 0x49, 0x02, 0x01 }.Concat(Encoding.ASCII.GetBytes("1HGCM82633A004352")).ToArray();

        Assert.Equal("1HGCM82633A004352", J1850Obd.DecodeVin(new[] { new Obd2Response(0xE8, payload) }));
    }

    [Fact]
    public void DecodeVin_MissingMessagesOrNoReply_ReturnsNull()
    {
        var partial = new[] { new Obd2Response(0x10, new byte[] { 0x49, 0x02, 0x01, 0, 0, 0, (byte)'1' }) };

        Assert.Null(J1850Obd.DecodeVin(partial));
        Assert.Null(J1850Obd.DecodeVin(Array.Empty<Obd2Response>()));
        Assert.Null(J1850Obd.DecodeVin(new[] { new Obd2Response(0x10, new byte[] { 0x7F, 0x09, 0x12 }) }));
    }

    [Fact]
    public void DecodeDtcs_ThreePerMessageNoCountByte_SkipsPadding()
    {
        var replies = new[]
        {
            new Obd2Response(0x10, new byte[] { 0x43, 0x01, 0x71, 0x01, 0x74, 0x03, 0x00 }), // P0171 P0174 P0300
            new Obd2Response(0x10, new byte[] { 0x43, 0x04, 0x20, 0x00, 0x00, 0x00, 0x00 }), // P0420 + padding
        };

        var codes = J1850Obd.DecodeDtcs(replies).Select(d => d.Code).ToArray();

        Assert.Equal(new[] { "P0171", "P0174", "P0300", "P0420" }, codes);
    }

    [Fact]
    public void DecodeDtcs_NoCodes_ReturnsEmpty()
    {
        Assert.Empty(J1850Obd.DecodeDtcs(new[] { new Obd2Response(0x10, new byte[] { 0x43, 0, 0, 0, 0, 0, 0 }) }));
    }

    [Fact]
    public void DecodeDtcs_Mode07_ReturnsPendingAndIgnoresMode03Replies()
    {
        var replies = new[]
        {
            new Obd2Response(0x10, new byte[] { 0x47, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00 }), // P0300 pending
            new Obd2Response(0x10, new byte[] { 0x43, 0x01, 0x71, 0x00, 0x00, 0x00, 0x00 }), // stray mode $03 reply
        };

        var dtc = Assert.Single(J1850Obd.DecodeDtcs(replies, Obd2Decoder.Mode07));

        Assert.Equal("P0300", dtc.Code);
        Assert.Equal(GseTechPro.Core.Enums.DtcStatus.Pending, dtc.Status);
    }
}
