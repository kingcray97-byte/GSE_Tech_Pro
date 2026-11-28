using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.RawChannels;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// <see cref="ReadOnlyRawChannel"/> is the wrapper the J2534 adapter puts around its real-device
/// channel. A recording fake stands in for the pass-thru transport: a refused request must never reach it.
/// (<c>J2534RawChannel</c> itself lives in the x86-only host assembly, which the AnyCPU test host
/// cannot load; it calls the same <see cref="RawRequestGuard"/>.)
/// </summary>
public class ReadOnlyRawChannelTests
{
    public static TheoryData<byte> RefusedServices => new() { 0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27, 0x34, 0x3D };

    public static TheoryData<byte> ReadOnlyServices => new() { 0x10, 0x3E, 0x19, 0x22 };

    private sealed class RecordingChannel : IRawDiagnosticChannel
    {
        public List<byte[]> Sent { get; } = new();

        public IReadOnlyList<ProtocolType> SupportedProtocols { get; } = new[] { ProtocolType.UDS, ProtocolType.OBD2 };

        public bool IsSimulated => false;

        public Task<DiagnosticChannelHandle> OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiagnosticChannelHandle { ChannelId = "c1", DeviceId = "dev", Protocol = addressing.Protocol, IsSimulated = false });

        public Task<RawDiagnosticResponse> SendRequestAsync(DiagnosticChannelHandle channel, byte[] payload, int timeoutMs, CancellationToken cancellationToken = default)
        {
            Sent.Add(payload);
            return Task.FromResult(new RawDiagnosticResponse { Data = new byte[] { (byte)(payload[0] + 0x40) } });
        }

        public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Theory]
    [MemberData(nameof(RefusedServices))]
    public async Task RefusesNonReadOnly_WithoutReachingTransport(byte service)
    {
        var inner = new RecordingChannel();
        var channel = new ReadOnlyRawChannel(inner);
        var handle = await channel.OpenChannelAsync(new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS });

        var response = await channel.SendRequestAsync(handle, new byte[] { service, 0x01, 0x00, 0x00 }, 1000);

        Assert.True(response.IsNegative);
        Assert.False(response.IsSimulated);
        Assert.Equal(service, response.Negative!.ServiceId);
        Assert.Equal(UdsNrc.ServiceNotSupported, response.Negative.Nrc);
        Assert.Equal("policyRefused", response.Negative.Name);
        Assert.Empty(inner.Sent);
    }

    [Theory]
    [MemberData(nameof(ReadOnlyServices))]
    public async Task ForwardsReadOnlyServices(byte service)
    {
        var inner = new RecordingChannel();
        var channel = new ReadOnlyRawChannel(inner);
        var handle = await channel.OpenChannelAsync(new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS });

        var response = await channel.SendRequestAsync(handle, new byte[] { service, 0x01, 0x00, 0x00 }, 1000);

        Assert.False(response.IsNegative);
        Assert.Single(inner.Sent);
    }

    [Fact]
    public async Task ForgedJ1939Handle_CannotDowngradeAnOpenedUdsChannel()
    {
        var inner = new RecordingChannel();
        var channel = new ReadOnlyRawChannel(inner);
        var real = await channel.OpenChannelAsync(new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS });
        var forged = new DiagnosticChannelHandle { ChannelId = real.ChannelId, DeviceId = "dev", Protocol = ProtocolType.J1939 };

        var response = await channel.SendRequestAsync(forged, new byte[] { 0x14, 0xFF, 0xFF, 0xFF }, 1000);

        Assert.Equal("policyRefused", response.Negative!.Name);
        Assert.Empty(inner.Sent);
    }

    [Fact]
    public void HasNoStateChangingEnableKnob()
    {
        var names = typeof(ReadOnlyRawChannel).GetMembers().Select(m => m.Name);

        Assert.DoesNotContain(names, n => n.Contains("Allow", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void J2534RawChannel_AndAdapter_AreWiredToTheGuard()
    {
        // The x86 host assembly cannot be loaded here, so assert the wiring in source form.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "GseTechPro.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var j2534 = Path.Combine(dir!.FullName, "src", "GseTechPro.Devices.Host32", "J2534");
        var rawChannel = File.ReadAllText(Path.Combine(j2534, "J2534RawChannel.cs"));
        var adapter = File.ReadAllText(Path.Combine(j2534, "J2534DiagnosticAdapter.cs"));

        var guardAt = rawChannel.IndexOf("RawRequestGuard.TryRefuse", StringComparison.Ordinal);
        var busAt = rawChannel.IndexOf("RequestAsync(payload", StringComparison.Ordinal);
        Assert.True(guardAt > 0 && busAt > guardAt, "J2534RawChannel must refuse before any bus access.");
        Assert.DoesNotContain("AllowStateChanging", rawChannel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("new ReadOnlyRawChannel(new J2534RawChannel(", adapter, StringComparison.Ordinal);
    }
}
