using System.Globalization;
using GseTechPro.App.Services;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.App.Tests;

public class DtcEmptyStateTextTests
{
    private static readonly DateTimeOffset ReadAt = new(2026, 11, 30, 15, 42, 10, TimeSpan.Zero);

    [Fact]
    public void Before_any_read_asks_to_connect()
    {
        Assert.Equal(DtcEmptyStateText.NotRead, DtcEmptyStateText.For(null, ProtocolType.OBD2));
    }

    [Fact]
    public void After_an_OBD2_read_with_no_codes_says_stored_and_pending_were_checked()
    {
        var text = DtcEmptyStateText.For(ReadAt, ProtocolType.OBD2, CultureInfo.InvariantCulture);

        Assert.Equal("No stored or pending OBD II trouble codes reported (read at 15:42:10). Click 'Read DTCs' to check again.", text);
    }

    [Fact]
    public void After_a_J1939_read_with_no_codes_does_not_mention_OBD2()
    {
        var text = DtcEmptyStateText.For(ReadAt, ProtocolType.J1939, CultureInfo.InvariantCulture);

        Assert.StartsWith("No trouble codes reported (read at 15:42:10)", text);
    }
}
