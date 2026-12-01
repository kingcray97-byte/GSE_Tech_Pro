using GseTechPro.Scope;
using Xunit;

namespace GseTechPro.Scope.Tests;

/// <summary>
/// Hantek slot discovery: a slot counts only when dsoHTDeviceConnect answers for it, as the SDK demos check.
/// </summary>
public class HantekDiscoveryTests
{
    [Fact]
    public void One_scope_in_slot_0_lists_only_slot_0()
    {
        Assert.Equal(new ushort[] { 0 }, Hantek6074BeDevice.PresentSlots(1, idx => idx == 0));
    }

    [Fact]
    public void Search_count_of_zero_checks_no_slot()
    {
        var checkedSlots = 0;

        var slots = Hantek6074BeDevice.PresentSlots(0, _ => { checkedSlots++; return true; });

        Assert.Empty(slots);
        Assert.Equal(0, checkedSlots);
    }

    [Fact]
    public void Stops_checking_once_the_search_count_is_reached()
    {
        var checkedSlots = new List<ushort>();

        var slots = Hantek6074BeDevice.PresentSlots(2, idx => { checkedSlots.Add(idx); return idx is 3 or 7 or 9; });

        Assert.Equal(new ushort[] { 3, 7 }, slots);
        Assert.Equal(7, checkedSlots.Max());
    }

    [Fact]
    public void Never_checks_beyond_slot_31()
    {
        var checkedSlots = new List<ushort>();

        Hantek6074BeDevice.PresentSlots(5, idx => { checkedSlots.Add(idx); return false; });

        Assert.Equal(Hantek6074BeDevice.MaxSupportedDevices, checkedSlots.Count);
        Assert.Equal(31, checkedSlots.Max());
    }
}
