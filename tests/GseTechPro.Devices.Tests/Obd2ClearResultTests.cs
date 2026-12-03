using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>OBD-II clear (service $04) replies per SAE J1979: only 44 means cleared.</summary>
public class Obd2ClearResultTests
{
    [Fact]
    public void PositiveReply_IsCleared()
    {
        // 2009 Audi A4 ECM 7E8 on 2026-12-02 (engine off, key on): 7F 04 78, then 44. The link waits
        // past the pending reply, so only the 44 reaches the check.
        Assert.Null(Obd2ClearResult.Evaluate(new[] { ("ECU 7E8", new byte[] { 0x44 }) }));
    }

    [Fact]
    public void ConditionsNotCorrect_IsRefused_WithEngineOffHint()
    {
        var message = Obd2ClearResult.Evaluate(new[] { ("ECU 7E8", new byte[] { 0x7F, 0x04, 0x22 }) });

        Assert.NotNull(message);
        Assert.Contains("7F 04 22", message);
        Assert.Contains("conditionsNotCorrect", message);
        Assert.Contains("not cleared", message);
        Assert.Contains("engine off", message);
    }

    [Fact]
    public void NoReply_IsNotCleared()
    {
        Assert.Contains("No ECU answered", Obd2ClearResult.Evaluate(Array.Empty<(string, byte[])>()));
    }

    [Fact]
    public void ReplyWithoutPositive_IsNotConfirmed()
    {
        Assert.Contains("did not confirm", Obd2ClearResult.Evaluate(new[] { ("ECU 7E8", new byte[] { 0x43, 0x00 }) }));
    }

    [Fact]
    public void OnlyResponsePending_IsNotConfirmed()
    {
        Assert.Contains("did not confirm", Obd2ClearResult.Evaluate(new[] { ("ECU 7E8", new byte[] { 0x7F, 0x04, 0x78 }) }));
    }

    [Fact]
    public void OneEcuRefuses_NamesWhichCleared()
    {
        var message = Obd2ClearResult.Evaluate(new[]
        {
            ("ECU $10", new byte[] { 0x44 }),
            ("ECU $18", new byte[] { 0x7F, 0x04, 0x22 }),
        });

        Assert.NotNull(message);
        Assert.Contains("ECU $10 cleared", message);
        Assert.Contains("ECU $18 answered 7F 04 22", message);
    }
}
