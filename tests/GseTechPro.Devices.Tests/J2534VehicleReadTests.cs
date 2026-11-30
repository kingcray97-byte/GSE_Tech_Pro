using System.Text;
using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.J1939;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Pieces of the J2534 vehicle-read path that run without hardware: J1939 VIN decoding
/// (PGN 65260), the shared VIN text extraction and 8-byte frame padding (ISO 15765-4).
/// </summary>
public class J2534VehicleReadTests
{
    [Fact]
    public void J1939Vin_StopsAtAsteriskDelimiter()
    {
        var payload = Encoding.ASCII.GetBytes("1FUJGLDR5CLBP8834*");

        Assert.Equal("1FUJGLDR5CLBP8834", J1939Vin.Decode(payload));
    }

    [Fact]
    public void J1939Vin_WithoutDelimiter_StillDecodes()
    {
        Assert.Equal("1FUJGLDR5CLBP8834", J1939Vin.Decode(Encoding.ASCII.GetBytes("1FUJGLDR5CLBP8834")));
    }

    [Fact]
    public void J1939Vin_TooShort_ReturnsNull()
    {
        Assert.Null(J1939Vin.Decode(Encoding.ASCII.GetBytes("1FUJGLDR*")));
        Assert.Null(J1939Vin.Decode(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }));
    }

    [Fact]
    public void VinText_DropsCharactersThatCannotBeInAVin()
    {
        // I, O and Q are never VIN characters (ISO 3779); spaces and control bytes are padding.
        var bytes = Encoding.ASCII.GetBytes("  1hgcm82633a004352\0");

        Assert.Equal("1HGCM82633A004352", VinText.Extract(bytes));
        Assert.Null(VinText.Extract(Encoding.ASCII.GetBytes("IOQIOQIOQIOQIOQIOQ")));
    }

    [Fact]
    public void PadFrame_PadsSingleFrameRequestToEightBytes()
    {
        // 02 09 02 = mode 09 PID 02 single frame; ECUs on ISO 15765-4 expect DLC 8.
        var padded = CanFraming.PadToClassicFrame(new byte[] { 0x02, 0x09, 0x02 });

        Assert.Equal(new byte[] { 0x02, 0x09, 0x02, 0, 0, 0, 0, 0 }, padded);
    }

    [Fact]
    public void PadFrame_PadsFlowControlToEightBytes()
    {
        Assert.Equal(8, CanFraming.PadToClassicFrame(new byte[] { 0x30, 0x00, 0x00 }).Length);
    }

    [Fact]
    public void PadFrame_RejectsOversizedFrame()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CanFraming.PadToClassicFrame(new byte[9]));
    }
}
