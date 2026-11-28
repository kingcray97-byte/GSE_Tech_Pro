using System.Threading.Channels;
using GseTechPro.Devices.Protocols.IsoTp;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Unit tests for <see cref="IsoTpSoftwareTransceiver"/>: segmentation, reassembly, and flow-control
/// handling over an in-memory frame loopback bus.
/// </summary>
public class IsoTpTransceiverTests
{
    private sealed class LoopbackTransceiver : IsoTpSoftwareTransceiver
    {
        private readonly Channel<byte[]> _tx = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();

        public ChannelWriter<byte[]> TxWriter => _tx.Writer;
        public ChannelReader<byte[]> TxReader => _tx.Reader;
        public ChannelWriter<byte[]> RxWriter => _rx.Writer;
        public ChannelReader<byte[]> RxReader => _rx.Reader;

        protected override Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
            => _tx.Writer.WriteAsync(frame.ToArray(), cancellationToken).AsTask();

        protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
            => (await _rx.Reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    }

    private static (LoopbackTransceiver Tool, LoopbackTransceiver Ecu) CreatePair()
    {
        var tool = new LoopbackTransceiver();
        var ecu = new LoopbackTransceiver();
        _ = ForwardAsync(tool.TxReader, ecu.RxWriter);
        _ = ForwardAsync(ecu.TxReader, tool.RxWriter);
        return (tool, ecu);

        static async Task ForwardAsync(ChannelReader<byte[]> source, ChannelWriter<byte[]> destination)
        {
            await foreach (var frame in source.ReadAllAsync())
                await destination.WriteAsync(frame);
        }
    }

    // Every test but the last expects a reply or a specific error, so long timeouts cost nothing there:
    // they only matter on a busy machine, where the fake ECU's task can start late (1 s was not always
    // enough under parallel test runs). The last test expects a timeout and keeps a short one.

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task SingleFrame_RoundTrips(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < length; i++) payload[i] = (byte)(i + 1);

        var (tool, ecu) = CreatePair();
        var ecuTask = Task.Run(async () =>
        {
            var request = await ecu.ReceiveAsync(10000);
            await ecu.SendAsync(request, 10000);
        });

        var response = await tool.SendAndReceiveAsync(payload, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(payload, response);
    }

    [Fact]
    public async Task MultiFrame_WithFlowControl_RoundTrips()
    {
        var payload = new byte[50];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)i;

        var (tool, ecu) = CreatePair();
        var ecuTask = Task.Run(async () =>
        {
            var request = await ecu.ReceiveAsync(10000);
            await ecu.SendAsync(request, 10000);
        });

        var response = await tool.SendAndReceiveAsync(payload, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(payload, response);
    }

    [Fact]
    public async Task MultiFrame_RespectsBlockSize()
    {
        var tool = new LoopbackTransceiver();
        var ecu = new LoopbackTransceiver { FlowControlBlockSize = 2 };
        _ = ForwardAsync(tool.TxReader, ecu.RxWriter);
        _ = ForwardAsync(ecu.TxReader, tool.RxWriter);

        var payload = new byte[50];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)i;

        var ecuTask = Task.Run(async () =>
        {
            var request = await ecu.ReceiveAsync(10000);
            Assert.Equal(payload, request);
            await ecu.SendAsync(request, 10000);
        });

        var response = await tool.SendAndReceiveAsync(payload, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(payload, response);

        static async Task ForwardAsync(ChannelReader<byte[]> source, ChannelWriter<byte[]> destination)
        {
            await foreach (var frame in source.ReadAllAsync())
                await destination.WriteAsync(frame);
        }
    }

    [Fact]
    public async Task FlowControl_Wait_IsRetried()
    {
        var payload = new byte[20]; // multi-frame so the tool expects a FC
        var tool = new LoopbackTransceiver();
        var ecu = new WaitInjectingTransceiver();
        _ = ForwardAsync(tool.TxReader, ecu.RxWriter);
        _ = ForwardAsync(ecu.TxReader, tool.RxWriter);

        var ecuTask = Task.Run(async () =>
        {
            var request = await ecu.ReceiveAsync(10000);
            await ecu.SendAsync(request, 10000);
        });

        var response = await tool.SendAndReceiveAsync(payload, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(payload, response);

        static async Task ForwardAsync(ChannelReader<byte[]> source, ChannelWriter<byte[]> destination)
        {
            await foreach (var frame in source.ReadAllAsync())
                await destination.WriteAsync(frame);
        }
    }

    /// <summary>
    /// A transceiver that injects one ISO-TP Wait (0x31) flow-control frame before the first CTS it
    /// would send, proving the sender retries on Wait.
    /// </summary>
    private sealed class WaitInjectingTransceiver : IsoTpSoftwareTransceiver
    {
        private readonly Channel<byte[]> _tx = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
        private int _ctsCount;

        public ChannelReader<byte[]> TxReader => _tx.Reader;
        public ChannelWriter<byte[]> RxWriter => _rx.Writer;

        protected override async Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            // Intercept the first CTS (0x30) and send Wait first.
            if (frame.Length > 0 && (frame.Span[0] & 0xF0) == 0x30 && Interlocked.Increment(ref _ctsCount) == 1)
            {
                await _tx.Writer.WriteAsync(new byte[] { 0x31, 0x00, 0x00 }, cancellationToken).ConfigureAwait(false);
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            await _tx.Writer.WriteAsync(frame.ToArray(), cancellationToken).ConfigureAwait(false);
        }

        protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
            => (await _rx.Reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    }

    [Fact]
    public async Task FlowControl_Overflow_Throws()
    {
        var payload = new byte[20]; // multi-frame
        var (tool, ecu) = CreatePair();

        var ecuTask = Task.Run(async () =>
        {
            var ff = await ecu.RxReader.ReadAsync();
            Assert.Equal(0x1, ff[0] >> 4);
            await ecu.TxWriter.WriteAsync(new byte[] { 0x32, 0x00, 0x00 });
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.SendAndReceiveAsync(payload, 10000));
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Reassembly_BadSequence_ThrowsTimeout()
    {
        var (tool, ecu) = CreatePair();

        var ecuTask = Task.Run(async () =>
        {
            var ff = await ecu.RxReader.ReadAsync();
            Assert.Equal(0x1, ff[0] >> 4);
            await ecu.TxWriter.WriteAsync(new byte[] { 0x30, 0x00, 0x00 });
            await ecu.TxWriter.WriteAsync(new byte[] { 0x22, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        });

        var payload = new byte[20];
        await Assert.ThrowsAsync<TimeoutException>(() => tool.SendAndReceiveAsync(payload, 500));
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
