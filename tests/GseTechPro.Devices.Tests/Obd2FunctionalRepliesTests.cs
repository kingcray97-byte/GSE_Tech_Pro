using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>Functional OBD-II replies on CAN (ISO 15765-4 / SAE J1979 timing).</summary>
public class Obd2FunctionalRepliesTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static byte[] Frame(params byte[] payload)
    {
        var f = new byte[8];
        f[0] = (byte)payload.Length;
        payload.CopyTo(f, 1);
        for (var i = 1 + payload.Length; i < 8; i++) f[i] = 0xAA;
        return f;
    }

    [Fact]
    public void AudiA4Clear_WaitsPastPending_AndKeepsBothEcus()
    {
        // 2009 Audi A4, $04 to 0x7DF: 7E9 44 at 51 ms, 7E8 7F 04 78 at 83 ms, 7E8 44 at 134 ms.
        var r = new Obd2FunctionalReplies(0x04, T0);
        r.Add(0x7E9, Frame(0x44), T0.AddMilliseconds(51));
        r.Add(0x7E8, Frame(0x7F, 0x04, 0x78), T0.AddMilliseconds(83));

        Assert.False(r.IsDone(T0.AddMilliseconds(200)));  // ECM still pending past the answer window

        r.Add(0x7E8, Frame(0x44), T0.AddMilliseconds(134));
        Assert.True(r.IsDone(T0.AddMilliseconds(200)));

        Assert.Equal(new byte[] { 0xE8, 0xE9 }, r.Responses.Select(x => x.EcuAddress));
        Assert.All(r.Responses, x => Assert.Equal(new byte[] { 0x44 }, x.Payload));
    }

    [Fact]
    public void NoReply_EndsAfterTheAnswerWindow()
    {
        var r = new Obd2FunctionalReplies(0x04, T0);

        Assert.False(r.IsDone(T0.AddMilliseconds(100)));
        Assert.True(r.IsDone(T0 + Obd2FunctionalReplies.AnswerWindow));
        Assert.Empty(r.Responses);
    }

    [Fact]
    public void PendingWithoutFinal_GivesUpAfterP2Star()
    {
        var r = new Obd2FunctionalReplies(0x04, T0);
        r.Add(0x7E8, Frame(0x7F, 0x04, 0x78), T0.AddMilliseconds(80));

        Assert.False(r.IsDone(T0.AddMilliseconds(4000)));
        Assert.True(r.IsDone(T0.AddMilliseconds(80) + Obd2FunctionalReplies.PendingWindow));
        Assert.Empty(r.Responses);
    }

    [Fact]
    public void Refusal_IsKeptAsTheFinalReply()
    {
        var r = new Obd2FunctionalReplies(0x04, T0);
        r.Add(0x7E8, Frame(0x7F, 0x04, 0x22), T0.AddMilliseconds(51));

        Assert.Equal(new byte[] { 0x7F, 0x04, 0x22 }, Assert.Single(r.Responses).Payload);
    }

    [Theory]
    [InlineData(0x7DF)] // our own request echoed
    [InlineData(0x7E0)] // another tester's physical request
    [InlineData(0x3B0)] // ordinary bus traffic
    public void FramesOutsideTheResponseIds_AreIgnored(uint id)
    {
        var r = new Obd2FunctionalReplies(0x04, T0);
        r.Add(id, Frame(0x44), T0.AddMilliseconds(10));
        Assert.Empty(r.Responses);
    }

    [Fact]
    public void RepliesToOtherServices_AndMultiFrames_AreIgnored()
    {
        var r = new Obd2FunctionalReplies(0x04, T0);
        r.Add(0x7E8, Frame(0x41, 0x0C, 0x00, 0x00), T0.AddMilliseconds(10));            // a mode $01 reply
        r.Add(0x7E8, new byte[] { 0x10, 0x14, 0x49, 0x02, 0x01, 0x57, 0x41, 0x55 }, T0); // first frame
        Assert.Empty(r.Responses);
    }
}
