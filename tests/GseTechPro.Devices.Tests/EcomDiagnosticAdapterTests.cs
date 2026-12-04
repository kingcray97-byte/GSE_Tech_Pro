using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Can.Ecom;
using GseTechPro.Devices.Protocols.J1939;
using Xunit;

namespace GseTechPro.Devices.Tests;

public class EcomDiagnosticAdapterTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    /// <summary>A bus that is busy only at <see cref="LiveBitrate"/> and answers a DM1 request with one code.</summary>
    private sealed class FakePort : IEcomCanPort
    {
        public int? LiveBitrate { get; init; }
        public List<(int Bitrate, bool ListenOnly)> Opens { get; } = new();
        public List<(uint Id, byte[] Data)> Sent { get; } = new();
        private readonly Queue<J1939CanFrame> _replies = new();
        private int? _open;

        public void Open(int bitrate, bool listenOnly)
        {
            Opens.Add((bitrate, listenOnly));
            _open = bitrate;
        }

        public void Close() => _open = null;

        public void Send(uint id, ReadOnlySpan<byte> data)
        {
            Assert.False(Opens[^1].ListenOnly, "sent while listen-only");
            Sent.Add((id, data.ToArray()));
            if (J1939PgnRequest.Decode(data.ToArray()) == J1939Pgn.Dm1)
                _replies.Enqueue(new J1939CanFrame(J1939Identifier.Build(6, 0, 0, 0xFE, 0xCA, 0x00),
                    new byte[] { 0x04, 0xFF, 0x6E, 0x00, 0x00, 0x01, 0xFF, 0xFF })); // amber lamp, SPN 110 FMI 0
        }

        public IReadOnlyList<J1939CanFrame> Read()
        {
            if (_open is null || _open != LiveBitrate)
                return Array.Empty<J1939CanFrame>();
            if (_replies.Count > 0)
                return new[] { _replies.Dequeue() };
            // Background EEC1 traffic.
            return new[] { new J1939CanFrame(J1939Identifier.Build(3, 0, 0, 0xF0, 0x04, 0x00), new byte[8]) };
        }

        public void Dispose() => Close();
    }

    [Fact]
    public async Task Connect_ListensAtEachRateBeforeTransmitting()
    {
        var port = new FakePort { LiveBitrate = 500_000 };
        var adapter = new EcomDiagnosticAdapter(port, ProtocolType.J1939, Short);

        await adapter.ConnectAsync();

        Assert.True(adapter.IsConnected);
        Assert.Equal(new[] { (250_000, true), (500_000, true), (500_000, false) }, port.Opens);
        Assert.Empty(port.Sent);
    }

    [Fact]
    public async Task Connect_SilentBus_NeverLeavesListenOnly()
    {
        var port = new FakePort { LiveBitrate = null };
        var adapter = new EcomDiagnosticAdapter(port, ProtocolType.J1939, Short);

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ConnectAsync());

        Assert.False(adapter.IsConnected);
        Assert.All(port.Opens, o => Assert.True(o.ListenOnly));
        Assert.Empty(port.Sent);
    }

    [Fact]
    public async Task ReadDtcs_RequestsDm1FromTheToolAddress()
    {
        var port = new FakePort { LiveBitrate = 250_000 };
        var adapter = new EcomDiagnosticAdapter(port, ProtocolType.J1939, Short);
        await adapter.ConnectAsync();

        var codes = await adapter.ReadDTCsAsync();

        var code = Assert.Single(codes);
        Assert.Equal((110, 0, DtcStatus.Active), (code.Spn, code.Fmi, code.Status));
        Assert.False(code.IsSimulated);
        Assert.Equal(0xF9u, J1939Identifier.Parse(port.Sent[0].Id).Sa);
        Assert.Equal(J1939Pgn.Dm1, J1939PgnRequest.Decode(port.Sent[0].Data));
    }

    [Fact]
    public async Task Clear_IsRefusedWithoutSending()
    {
        var port = new FakePort { LiveBitrate = 250_000 };
        var adapter = new EcomDiagnosticAdapter(port, ProtocolType.J1939, Short);
        await adapter.ConnectAsync();

        await Assert.ThrowsAsync<NotSupportedException>(
            () => adapter.ClearDTCsAsync(new ClearDTCsParams { Confirmed = true }));
        Assert.Empty(port.Sent);
    }

    [Fact]
    public async Task OtherProtocols_AreRefused()
    {
        var port = new FakePort { LiveBitrate = 500_000 };
        var adapter = new EcomDiagnosticAdapter(port, ProtocolType.OBD2, Short);

        await Assert.ThrowsAsync<NotSupportedException>(() => adapter.ConnectAsync());
        Assert.Empty(port.Opens);
    }

    [Fact]
    public void Discover_ListsAdaptersOnlyWhenTheDriverLoads()
    {
        Assert.Empty(EcomDiagnosticAdapter.Discover(() => "missing", () => new uint[] { 16 }));

        var device = Assert.Single(EcomDiagnosticAdapter.Discover(() => null, () => new uint[] { 16 }));
        Assert.Equal((DeviceKinds.Ecom, false), (device.Kind, device.IsSimulated));
        Assert.Equal(16u, EcomDiagnosticAdapter.SerialFromDeviceId(device.Id));
        Assert.Null(EcomDiagnosticAdapter.SerialFromDeviceId("j2534:nexiq"));
    }
}
