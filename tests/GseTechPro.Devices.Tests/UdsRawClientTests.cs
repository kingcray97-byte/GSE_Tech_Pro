using System.Threading.Channels;
using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Protocols.IsoTp;
using GseTechPro.Devices.Protocols.Uds;
using Xunit;

namespace GseTechPro.Devices.Tests;

public class UdsRawClientTests
{
    private sealed class LoopbackTransceiver : IsoTpSoftwareTransceiver
    {
        private readonly Channel<byte[]> _tx = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();

        public ChannelReader<byte[]> TxReader => _tx.Reader;
        public ChannelWriter<byte[]> RxWriter => _rx.Writer;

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

    // The fake ECU answers in every test but the last, so long timeouts cost nothing there: the client
    // returns as soon as the reply arrives. They only matter on a busy machine, where the ECU's task
    // can start late (1 s was not always enough under parallel test runs).

    [Fact]
    public async Task PositiveResponse_ReturnsData()
    {
        var (tool, ecu) = CreatePair();
        var request = new byte[] { 0x22, 0x01, 0x00 };
        var expectedResponse = new byte[] { 0x62, 0x01, 0x00, 0xAB, 0xCD };

        var ecuTask = Task.Run(async () =>
        {
            var received = await ecu.ReceiveAsync(10000);
            Assert.Equal(request, received);
            await ecu.SendAsync(expectedResponse, 10000);
        });

        var client = new UdsRawClient(tool);
        var response = await client.RequestAsync(request, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(response.IsNegative);
        Assert.Equal(expectedResponse, response.Data);
    }

    [Fact]
    public async Task NegativeResponse_DecodesNrcAndName()
    {
        var (tool, ecu) = CreatePair();
        var request = new byte[] { 0x22, 0x02, 0x00 };
        var negativeResponse = new byte[] { 0x7F, 0x22, 0x31 };

        var ecuTask = Task.Run(async () =>
        {
            var received = await ecu.ReceiveAsync(10000);
            Assert.Equal(request, received);
            await ecu.SendAsync(negativeResponse, 10000);
        });

        var client = new UdsRawClient(tool);
        var response = await client.RequestAsync(request, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(response.IsNegative);
        Assert.NotNull(response.Negative);
        Assert.Equal(0x22, response.Negative.ServiceId);
        Assert.Equal(0x31, response.Negative.Nrc);
        Assert.Equal("requestOutOfRange", response.Negative.Name);
    }

    [Fact]
    public async Task ResponsePending_0x78_RetriesUntilRealResponse()
    {
        var (tool, ecu) = CreatePair();
        var request = new byte[] { 0x22, 0x01, 0x01 };
        var pendingResponse = new byte[] { 0x7F, 0x22, 0x78 };
        var realResponse = new byte[] { 0x62, 0x01, 0x01, 0x01, 0x02, 0x03, 0x04 };

        var ecuTask = Task.Run(async () =>
        {
            var received = await ecu.ReceiveAsync(10000);
            Assert.Equal(request, received);
            await ecu.SendAsync(pendingResponse, 10000);
            await Task.Delay(50);
            await ecu.SendAsync(realResponse, 10000);
        });

        var client = new UdsRawClient(tool);
        var response = await client.RequestAsync(request, 10000);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(response.IsNegative);
        Assert.Equal(realResponse, response.Data);
    }

    [Fact]
    public async Task ResponsePending_0x78_TimesOutEventually()
    {
        var (tool, ecu) = CreatePair();
        var request = new byte[] { 0x22, 0x01, 0x01 };
        var pendingResponse = new byte[] { 0x7F, 0x22, 0x78 };

        var ecuTask = Task.Run(async () =>
        {
            var received = await ecu.ReceiveAsync(5000);
            Assert.Equal(request, received);
            await ecu.SendAsync(pendingResponse, 5000);
        });

        // The budget covers the first reply too, so it must leave room for the fake ECU's task to
        // start on a busy machine (300 ms was not always enough). The ECU then stays silent, so the
        // client returns the 0x78 negative once the budget runs out.
        var client = new UdsRawClient(tool);
        var response = await client.RequestAsync(request, 1500);
        await ecuTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(response.IsNegative);
        Assert.Equal(UdsNrc.RequestCorrectlyReceivedResponsePending, response.Negative!.Nrc);
    }
}
