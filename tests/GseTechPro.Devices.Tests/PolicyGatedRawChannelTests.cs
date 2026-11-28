using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// End-to-end policy-gate tests through <see cref="PolicyGatedRawChannel"/> wrapping the simulator
/// raw channel (ADR-015 §5).
/// </summary>
public class PolicyGatedRawChannelTests
{
    private static readonly DiagnosticChannelAddressing UdsAddressing = new()
    {
        Protocol = ProtocolType.UDS,
        RequestId = 0x7E0,
        ResponseId = 0x7E8,
        IsExtended = false,
    };

    private static UdsPolicyRequest FullGateRequest() => new()
    {
        PackageCapabilities = new[] { "allison:clear" },
        RequiredCapability = "allison:clear",
        AppPolicyAllowsStateChanging = true,
        HasSafetyWarning = true,
        UserConfirmed = true,
    };

    private static async Task<(PolicyGatedRawChannel Gated, DiagnosticChannelHandle Handle)> OpenAsync(UdsPolicyRequest request)
    {
        var (gated, handle, _) = await OpenWithInnerAsync(request);
        return (gated, handle);
    }

    private static async Task<(PolicyGatedRawChannel Gated, DiagnosticChannelHandle Handle, SimulatedRawChannel Inner)> OpenWithInnerAsync(UdsPolicyRequest request)
    {
        var inner = new SimulatedRawChannel();
        var gated = new PolicyGatedRawChannel(inner, request);
        var handle = await gated.OpenChannelAsync(UdsAddressing);
        return (gated, handle, inner);
    }

    [Fact]
    public async Task ReadOnlyService_0x19_AllowedWithoutConfirmation()
    {
        var (gated, handle) = await OpenAsync(new UdsPolicyRequest());

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal(0x59, response.Data[0]);
    }

    [Fact]
    public async Task ReadOnlyService_0x22_AllowedWithoutConfirmation()
    {
        var (gated, handle) = await OpenAsync(new UdsPolicyRequest());

        var response = await gated.SendRequestAsync(handle, new byte[] { 0x22, 0x01, 0x00 }, 3000);

        Assert.False(response.IsNegative);
        Assert.Equal(0x62, response.Data[0]);
    }

    [Fact]
    public async Task StateChangingService_0x14_RefusedWithoutGate()
    {
        var (gated, handle) = await OpenAsync(new UdsPolicyRequest());

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
        Assert.Equal(UdsServices.ClearDiagnosticInformation, response.Negative!.ServiceId);
        Assert.Equal("policyRefused", response.Negative.Name);
    }

    [Fact]
    public async Task StateChangingService_0x14_AllowedWithFullGate_AndSimulatorKnob()
    {
        var (gated, handle, inner) = await OpenWithInnerAsync(FullGateRequest());
        inner.SetAllowStateChanging(handle, true);

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.False(response.IsNegative);
        Assert.True(response.IsSimulated);
        Assert.Equal(0x54, response.Data[0]);
    }

    [Fact]
    public async Task StateChangingService_0x14_FullGateButNoSimulatorKnob_StillRefused()
    {
        var (gated, handle) = await OpenAsync(FullGateRequest());

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
        Assert.Equal("policyRefused", response.Negative!.Name);
        Assert.True(response.IsSimulated);
    }

    [Fact]
    public async Task SimulatorKnob_DoesNotBypassPolicyGate()
    {
        var (gated, handle, inner) = await OpenWithInnerAsync(new UdsPolicyRequest());
        inner.SetAllowStateChanging(handle, true);

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
        Assert.Equal("policyRefused", response.Negative!.Name);
    }

    [Fact]
    public async Task UnknownService_Refused()
    {
        var (gated, handle) = await OpenAsync(FullGateRequest());

        var response = await gated.SendRequestAsync(handle, new byte[] { 0xAA, 0x01, 0x00, 0x00 }, 3000);

        Assert.True(response.IsNegative);
        Assert.Equal(0xAA, response.Negative!.ServiceId);
        Assert.Equal("policyRefused", response.Negative.Name);
    }

    [Fact]
    public async Task StateChangingService_MissingCapability_Refused()
    {
        var request = FullGateRequest() with { PackageCapabilities = Array.Empty<string>() };
        var (gated, handle) = await OpenAsync(request);

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
    }

    [Fact]
    public async Task StateChangingService_NoUserConfirmation_Refused()
    {
        var request = FullGateRequest() with { UserConfirmed = false };
        var (gated, handle) = await OpenAsync(request);

        var response = await gated.SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);

        Assert.True(response.IsNegative);
    }
}
