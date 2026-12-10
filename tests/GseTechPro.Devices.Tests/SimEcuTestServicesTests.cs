using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>The simulator ECU answers the Onboard Test services ($2F, $31, $11, $2E) — only behind the knob.</summary>
public class SimEcuTestServicesTests
{
    private static readonly DiagnosticChannelAddressing Uds = new() { Protocol = ProtocolType.UDS, RequestId = 0x7E0 };

    [Theory]
    [InlineData(new byte[] { 0x2F, 0x12, 0x34, 0x03, 0x01 }, new byte[] { 0x6F, 0x12, 0x34, 0x03, 0x01 })]
    [InlineData(new byte[] { 0x31, 0x01, 0x02, 0x03, 0xAA }, new byte[] { 0x71, 0x01, 0x02, 0x03 })]
    [InlineData(new byte[] { 0x11, 0x01 }, new byte[] { 0x51, 0x01 })]
    [InlineData(new byte[] { 0x2E, 0x01, 0x48, 0x00 }, new byte[] { 0x6E, 0x01, 0x48 })]
    public void Ecu_AnswersPositively(byte[] request, byte[] expected) =>
        Assert.Equal(expected, new AllisonSimEcu().HandleUdsRequest(request));

    [Theory]
    [InlineData(new byte[] { 0x2F, 0x12 }, 0x13)]
    [InlineData(new byte[] { 0x31, 0x09, 0x02, 0x03 }, 0x12)]
    [InlineData(new byte[] { 0x11 }, 0x13)]
    public void Ecu_BadRequests_GetNrc(byte[] request, byte nrc) =>
        Assert.Equal(new byte[] { 0x7F, request[0], nrc }, new AllisonSimEcu().HandleUdsRequest(request));

    [Fact]
    public async Task Channel_RefusesWithoutKnob_AnswersWithKnob()
    {
        var channel = new SimulatedRawChannel(new AllisonSimEcu());
        var handle = await channel.OpenChannelAsync(Uds);
        var request = new byte[] { 0x2F, 0x12, 0x34, 0x00 };

        var refused = await channel.SendRequestAsync(handle, request, 3000);
        channel.SetAllowStateChanging(handle, true);
        var answered = await channel.SendRequestAsync(handle, request, 3000);

        Assert.True(refused.IsNegative);
        Assert.False(answered.IsNegative);
        Assert.Equal(new byte[] { 0x6F, 0x12, 0x34, 0x00 }, answered.Data);
        Assert.True(answered.IsSimulated);
    }
}
