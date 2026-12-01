using GseTechPro.App.Services;
using Xunit;

namespace GseTechPro.App.Tests;

public class ScopeSampleRateLabelTests
{
    [Fact]
    public void After_a_capture_shows_the_rate_the_scope_actually_used()
    {
        // Auto setup asked for 20 MS/s; the Hantek captured at 500 kS/s.
        Assert.Equal("500 kS/s", ScopeSampleRateLabel.For(20_000_000, 500_000, deviceSetsRate: true));
    }

    [Fact]
    public void Before_a_capture_on_a_scope_that_sets_its_own_rate_shows_Auto()
    {
        Assert.Equal(ScopeSampleRateLabel.Auto, ScopeSampleRateLabel.For(20_000_000, null, deviceSetsRate: true));
    }

    [Fact]
    public void Before_a_capture_on_a_scope_that_honours_the_request_shows_the_requested_rate()
    {
        Assert.Equal("1 MS/s", ScopeSampleRateLabel.For(1_000_000, null, deviceSetsRate: false));
    }

    [Fact]
    public void A_non_positive_capture_rate_is_ignored()
    {
        Assert.Equal("1 MS/s", ScopeSampleRateLabel.For(1_000_000, 0, deviceSetsRate: false));
    }
}
