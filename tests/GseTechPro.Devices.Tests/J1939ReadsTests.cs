using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.J1939;
using Xunit;

namespace GseTechPro.Devices.Tests;

public class J1939ReadsTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    private static J1939CanFrame Frame(uint pgn, params byte[] data) =>
        new(J1939Identifier.Build(6, 0, 0, (pgn >> 8) & 0xFF, pgn & 0xFF, 0x00), data);

    private static Func<IReadOnlyList<J1939CanFrame>> Bus(params J1939CanFrame[] frames)
    {
        var queue = new Queue<J1939CanFrame>(frames);
        return () => queue.Count > 0 ? new[] { queue.Dequeue() } : Array.Empty<J1939CanFrame>();
    }

    [Fact]
    public async Task SingleFrameDm1_IsReportedOnce()
    {
        var dm1 = Frame(J1939Pgn.Dm1, 0x40, 0xFF, 0x6E, 0x00, 0x00, 0x01, 0xFF, 0xFF); // SPN 110 FMI 0

        var codes = await J1939Reads.ReadDtcsAsync(new(), _ => { }, Bus(dm1, dm1), Short, default);

        var code = Assert.Single(codes);
        Assert.Equal((110, 0, DtcStatus.Active), (code.Spn, code.Fmi, code.Status));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0xFF)]
    public void FillerEntry_IsNotACode(byte filler)
    {
        var message = J1939DtcCodec.DecodeDmMessage(
            new byte[] { 0x00, 0xFF, filler, filler, filler, filler, 0xFF, 0xFF }, isDm2: false);

        Assert.Empty(message.Dtcs);
    }

    [Fact]
    public async Task LiveData_KeepsTheNewestValue()
    {
        var older = Frame(J1939Pgn.EngineTemperature1, 80, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
        var newer = Frame(J1939Pgn.EngineTemperature1, 90, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);

        var readings = await J1939Reads.ReadLiveDataAsync(_ => { }, Bus(older, newer), Short, default);

        Assert.Equal(50, Assert.Single(readings).Value); // SPN 110: raw - 40 degC
    }

    [Fact]
    public async Task SilentBus_HearsNothing()
    {
        Assert.False(await J1939Reads.HearsTrafficAsync(Bus(), Short, default));
        Assert.True(await J1939Reads.HearsTrafficAsync(Bus(Frame(J1939Pgn.Dm1, 0)), Short, default));
    }
}
