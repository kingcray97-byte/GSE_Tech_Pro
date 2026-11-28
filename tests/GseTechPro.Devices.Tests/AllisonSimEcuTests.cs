using System.Text;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Obd2;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Tests for the simulated Allison TCM fixture (<see cref="AllisonSimEcu"/>) and the in-process
/// <see cref="SimulatedRawChannel"/>.
/// </summary>
public class AllisonSimEcuTests
{
    private static readonly DiagnosticChannelAddressing UdsAddressing = new()
    {
        Protocol = ProtocolType.UDS,
        RequestId = 0x7E0,
        ResponseId = 0x7E8,
        IsExtended = false,
    };

    private static readonly DiagnosticChannelAddressing J1939Addressing = new()
    {
        Protocol = ProtocolType.J1939,
        TargetAddress = 0x03,
        SourceAddress = 0xF9,
        IsExtended = true,
    };

    [Fact]
    public async Task Uds_ReadDtcInformation_ReturnsSimulatedDtcs()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal(0x59, response.Data[0]);
        Assert.Equal(0x02, response.Data[1]);
        // Three 3-byte DTCs + status = 12 bytes after the 4-byte header.
        Assert.True(response.Data.Length > 4);
    }

    [Fact]
    public async Task Uds_InjectedDtc_RoundTripsDisplayCode()
    {
        var ecu = new AllisonSimEcu(udsDtcs: new[]
        {
            new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
        });
        var channel = new SimulatedRawChannel(ecu);
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);

        var readouts = UdsDecoder.DecodeReadDtcInformation(response.Data);
        var dtc = Assert.Single(readouts);
        Assert.Equal("C1312", dtc.Code);
        Assert.Equal(DtcStatus.Active, dtc.Status);
        Assert.Equal(ProtocolType.UDS, dtc.Protocol);
    }

    [Fact]
    public void UdsDtcCodec_RoundTripsC1312()
    {
        var (high, middle, low) = UdsDtcCodec.Encode3Byte("C1312");
        Assert.Equal("C1312", UdsDtcCodec.Decode3Byte(high, middle, low));
    }

    [Fact]
    public async Task Uds_ReadDid0100_ReturnsSimulatedValue()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, new byte[] { 0x22, 0x01, 0x00 }, 3000);

        Assert.False(response.IsNegative);
        Assert.Equal(0x62, response.Data[0]);
        Assert.Equal(new byte[] { 0x62, 0x01, 0x00, 0xAB, 0xCD, 0xEF }, response.Data);
    }

    [Fact]
    public async Task Uds_ReadDid0101_PendingThenValue()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var first = await channel.SendRequestAsync(handle, new byte[] { 0x22, 0x01, 0x01 }, 3000);
        Assert.True(first.IsNegative);
        Assert.Equal(UdsNrc.RequestCorrectlyReceivedResponsePending, first.Negative!.Nrc);

        var second = await channel.SendRequestAsync(handle, new byte[] { 0x22, 0x01, 0x01 }, 3000);
        Assert.False(second.IsNegative);
        Assert.Equal(0x62, second.Data[0]);
    }

    [Fact]
    public async Task Uds_UnknownDid_ReturnsRequestOutOfRange()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, new byte[] { 0x22, 0xAB, 0xCD }, 3000);

        Assert.True(response.IsNegative);
        Assert.Equal(0x31, response.Negative!.Nrc);
    }

    [Fact]
    public async Task Uds_Clear_RefusedByDefault_AndDtcsRemain()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal("policyRefused", response.Negative!.Name);

        var dtcs = await channel.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
        Assert.True(dtcs.Data.Length > 4);
    }

    [Fact]
    public async Task Uds_Clear_AllowedThroughRawChannel_WhenSimulatorKnobEnabled()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);
        channel.SetAllowStateChanging(handle, true);

        var response = await channel.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        // With the explicit simulator-only knob the fixture ECU accepts the clear.
        Assert.False(response.IsNegative);
        Assert.Equal(0x54, response.Data[0]);

        var dtcs = await channel.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
        Assert.False(dtcs.IsNegative);
        // After clear there are no DTCs: header only (4 bytes in 3-byte UDS DTC format).
        Assert.Equal(4, dtcs.Data.Length);
    }

    [Fact]
    public async Task Uds_UnknownService_ReturnsServiceNotSupported()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, new byte[] { 0x2F, 0x01, 0x00, 0x03 }, 3000);

        Assert.True(response.IsNegative);
        Assert.Equal(UdsNrc.ServiceNotSupported, response.Negative!.Nrc);
    }

    [Fact]
    public async Task J1939_RequestDm1_ReturnsSimulatedDtcs()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(J1939Addressing);

        var response = await channel.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm1), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        // DM1 payload: 2 lamp bytes + N * 4-byte DTCs.
        Assert.True(response.Data.Length >= 2);
    }

    [Fact]
    public async Task J1939_InjectedDm1_ReturnsInjectedSpn()
    {
        var ecu = new AllisonSimEcu(j1939ActiveDtcs: new[]
        {
            new SimulatedJ1939Dtc(1312, 4),
        });
        var channel = new SimulatedRawChannel(ecu);
        var handle = await channel.OpenChannelAsync(J1939Addressing);

        var response = await channel.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm1), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);

        var message = J1939DtcCodec.DecodeDmMessage(response.Data, isDm2: false);
        var dtc = Assert.Single(message.Dtcs);
        Assert.Equal(1312, dtc.Spn);
        Assert.Equal(4, dtc.Fmi);
    }

    [Fact]
    public async Task J1939_RequestDm3_RefusedWithoutStateChangingFlag()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(J1939Addressing);

        var response = await channel.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm3), 3000);

        Assert.True(response.IsNegative);
    }

    [Fact]
    public async Task J1939_RequestDm3_AllowedWithStateChangingFlag()
    {
        var channel = new SimulatedRawChannel();
        var handle = await channel.OpenChannelAsync(J1939Addressing);
        channel.SetAllowStateChanging(handle, true);

        var response = await channel.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm3), 3000);

        Assert.False(response.IsNegative);
    }

    [Fact]
    public void EcuFixture_DtcCodes_AreMarkedSimulated()
    {
        Assert.All(AllisonSimEcu.UdsDtcs, d =>
        {
            // U0001/U0002/U0003 are valid-format placeholders with a simulated description.
            Assert.StartsWith("U", d.Code);
            Assert.True(d.Code.Length == 5, "UDS DTC code must be 5 characters.");
        });

        Assert.All(AllisonSimEcu.J1939ActiveDtcs, d =>
        {
            Assert.True(d.Spn >= 99997, "Simulated SPNs are high-numbered placeholders.");
        });
    }
}
