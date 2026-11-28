using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Every public raw-request entry point must refuse state-changing (0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27)
/// and unknown/non-whitelisted (0x34, 0x3D) UDS services unless all four gate inputs are present, and
/// real-device paths can never receive those inputs. Read-only services (0x10, 0x3E, 0x19, 0x22) pass.
/// </summary>
public class RawRequestSafetyGateTests
{
    public static TheoryData<byte> RefusedServices => new()
    {
        0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27, 0x34, 0x3D,
    };

    public static TheoryData<byte> ReadOnlyServices => new()
    {
        0x10, 0x3E, 0x19, 0x22,
    };

    private static byte[] Request(byte service) => new byte[] { service, 0x01, 0x00, 0x00 };

    private static readonly DiagnosticChannelAddressing UdsAddressing = new()
    {
        Protocol = ProtocolType.UDS,
        RequestId = 0x7E0,
        ResponseId = 0x7E8,
    };

    // ---- RawRequestGuard ----

    public static TheoryData<byte> ObdModes => new()
    {
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A,
    };

    [Theory]
    [MemberData(nameof(ObdModes))]
    public void Guard_RefusesEveryObdMode_OnUdsAndObd2(byte mode)
    {
        // ADR-015 §5a: J1979 modes (read ones too) are served only by the built-in OBD II path.
        foreach (var protocol in new[] { ProtocolType.UDS, ProtocolType.OBD2 })
        {
            var refusal = RawRequestGuard.TryRefuse(protocol, new byte[] { mode, 0x00 }, isSimulated: false);

            Assert.NotNull(refusal);
            Assert.Equal(mode, refusal!.Negative!.ServiceId);
            Assert.Equal("policyRefused", refusal.Negative.Name);
        }
    }

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public void Guard_RefusesNonReadOnly_OnUdsAndObd2(byte service)
    {
        foreach (var protocol in new[] { ProtocolType.UDS, ProtocolType.OBD2 })
        {
            var refusal = RawRequestGuard.TryRefuse(protocol, Request(service), isSimulated: false);

            Assert.NotNull(refusal);
            Assert.True(refusal!.IsNegative);
            Assert.False(refusal.IsSimulated);
            Assert.Equal(service, refusal.Negative!.ServiceId);
            Assert.Equal(UdsNrc.ServiceNotSupported, refusal.Negative.Nrc);
            Assert.Equal("policyRefused", refusal.Negative.Name);
        }
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public void Guard_AllowsReadOnly(byte service) =>
        Assert.Null(RawRequestGuard.TryRefuse(ProtocolType.UDS, Request(service), isSimulated: false));

    [Fact]
    public void Guard_PreservesSimulatedFlag()
    {
        var refusal = RawRequestGuard.TryRefuse(ProtocolType.UDS, Request(0x14), isSimulated: true);

        Assert.True(refusal!.IsSimulated);
        Assert.True(refusal.Negative!.IsSimulated);
    }

    [Fact]
    public void Guard_DoesNotClassifyJ1939PayloadsByFirstByte() =>
        Assert.Null(RawRequestGuard.TryRefuse(ProtocolType.J1939, Request(0x14), isSimulated: true));

    // ---- Simulator channel ----

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public async Task Simulator_RefusesNonReadOnly_ByDefault(byte service)
    {
        var channel = new SimulatedRawChannel(new AllisonSimEcu());
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, Request(service), 3000);

        Assert.True(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal("policyRefused", response.Negative!.Name);
        Assert.Equal(service, response.Negative.ServiceId);
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public async Task Simulator_ReadOnlyServices_ReachEcu(byte service)
    {
        var channel = new SimulatedRawChannel(new AllisonSimEcu());
        var handle = await channel.OpenChannelAsync(UdsAddressing);

        var response = await channel.SendRequestAsync(handle, Request(service), 3000);

        Assert.True(response.IsSimulated);
        Assert.NotEqual("policyRefused", response.Negative?.Name);
    }

    [Fact]
    public async Task Simulator_Knob_IsPerChannelHandle()
    {
        var channel = new SimulatedRawChannel(new AllisonSimEcu());
        var enabled = await channel.OpenChannelAsync(UdsAddressing);
        var other = await channel.OpenChannelAsync(UdsAddressing);
        channel.SetAllowStateChanging(enabled, true);

        var refused = await channel.SendRequestAsync(other, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);
        var allowed = await channel.SendRequestAsync(enabled, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.Equal("policyRefused", refused.Negative!.Name);
        Assert.False(allowed.IsNegative);
        Assert.True(allowed.IsSimulated);
    }

    [Fact]
    public async Task SimulatorAdapter_CastToRawChannel_RefusesStateChanging()
    {
        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.J1939, SimulatorDeviceProvider.DefaultSeed);
        await adapter.ConnectAsync();
        var raw = (IRawDiagnosticChannel)adapter;
        var handle = await raw.OpenChannelAsync(UdsAddressing);

        foreach (var service in new byte[] { 0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27, 0x34, 0x3D })
        {
            var response = await raw.SendRequestAsync(handle, Request(service), 3000);
            Assert.True(response.IsNegative);
            Assert.Equal("policyRefused", response.Negative!.Name);
        }
    }

    // ---- PolicyGatedRawChannel: gate inputs missing, one at a time ----

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public async Task PolicyGated_RefusesWithoutAnyGateInput(byte service)
    {
        var inner = new SimulatedRawChannel(new AllisonSimEcu());
        var gated = new PolicyGatedRawChannel(inner, new UdsPolicyRequest());
        var handle = await gated.OpenChannelAsync(UdsAddressing);
        inner.SetAllowStateChanging(handle, true); // even with the simulator knob on

        var response = await gated.SendRequestAsync(handle, Request(service), 3000);

        Assert.True(response.IsNegative);
        Assert.Equal("policyRefused", response.Negative!.Name);
    }

    [Theory]
    [InlineData(0x34)]
    [InlineData(0x3D)]
    public async Task PolicyGated_UnknownServices_RefusedEvenWithAllFourGateInputs(byte service)
    {
        var inner = new SimulatedRawChannel(new AllisonSimEcu());
        var full = new UdsPolicyRequest
        {
            PackageCapabilities = new[] { "x" },
            RequiredCapability = "x",
            AppPolicyAllowsStateChanging = true,
            HasSafetyWarning = true,
            UserConfirmed = true,
        };
        var gated = new PolicyGatedRawChannel(inner, full);
        var handle = await gated.OpenChannelAsync(UdsAddressing);
        inner.SetAllowStateChanging(handle, true);

        var response = await gated.SendRequestAsync(handle, Request(service), 3000);

        Assert.True(response.IsNegative);
        Assert.Equal("policyRefused", response.Negative!.Name);
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public async Task PolicyGated_ReadOnlyServices_PassWithNoGateInputs(byte service)
    {
        var gated = new PolicyGatedRawChannel(new SimulatedRawChannel(new AllisonSimEcu()), new UdsPolicyRequest());
        var handle = await gated.OpenChannelAsync(UdsAddressing);

        var response = await gated.SendRequestAsync(handle, Request(service), 3000);

        Assert.NotEqual("policyRefused", response.Negative?.Name);
    }

    [Fact]
    public async Task Simulator_J1939Dm3_NeedsSimulatorKnob()
    {
        var inner = new SimulatedRawChannel(new AllisonSimEcu());
        var handle = await inner.OpenChannelAsync(new DiagnosticChannelAddressing
        {
            Protocol = ProtocolType.J1939, TargetAddress = 0x03, SourceAddress = 0xF9, IsExtended = true,
        });

        var refused = await inner.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm3), 3000);
        inner.SetAllowStateChanging(handle, true);
        var allowed = await inner.SendRequestAsync(handle, J1939PgnRequest.Encode(J1939Pgn.Dm3), 3000);

        Assert.True(refused.IsNegative);
        Assert.False(allowed.IsNegative);
        Assert.True(allowed.IsSimulated);
    }
}
