using System.Diagnostics;

namespace GseTechPro.Devices.Protocols.IsoTp;

/// <summary>
/// A software ISO 15765-2 transport transceiver: segments outgoing payloads into CAN frames,
/// reassembles incoming multi-frame payloads, and handles flow-control (CTS/Wait/Overflow, BS,
/// STmin). It is pure over the abstract <see cref="SendFrameAsync"/>/<see cref="ReceiveFrameAsync"/>
/// frame methods so it can be unit-tested with an in-memory bus.
///
/// Where the underlying device exposes native ISO 15765 (e.g. a J2534 pass-thru with
/// FLOW_CONTROL_FILTER), use a device-specific implementation instead.
/// </summary>
public abstract class IsoTpSoftwareTransceiver
{
    /// <summary>Default total timeout for a request/response exchange.</summary>
    public int DefaultTimeoutMs { get; init; } = 1000;

    /// <summary>Block size sent in flow-control CTS frames (0 = no limit).</summary>
    public byte FlowControlBlockSize { get; init; } = 0;

    /// <summary>Separation time sent in flow-control CTS frames (0 = as fast as possible).</summary>
    public byte FlowControlStMin { get; init; } = 0;

    /// <summary>Sends one CAN frame (up to 8 bytes, including the ISO-TP PCI byte).</summary>
    protected abstract Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken);

    /// <summary>Receives one CAN frame. The implementation is responsible for filtering by CAN id.</summary>
    protected abstract Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken);

    /// <summary>Sends <paramref name="request"/> and awaits a single ISO-TP response payload.</summary>
    /// <exception cref="TimeoutException">A flow-control or response frame did not arrive in time.</exception>
    /// <exception cref="InvalidOperationException">The peer returned an overflow flow-control frame.</exception>
    public async Task<byte[]> SendAndReceiveAsync(byte[] request, int? timeoutMs = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = timeoutMs ?? DefaultTimeoutMs;
        await SendPayloadAsync(request, budget, cancellationToken).ConfigureAwait(false);
        return await ReceivePayloadAsync(budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Awaits a single ISO-TP response payload without sending a request.</summary>
    /// <remarks>Used after a UDS 0x78 response-pending to receive the follow-up frame.</remarks>
    public Task<byte[]> ReceiveAsync(int? timeoutMs = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = timeoutMs ?? DefaultTimeoutMs;
        return ReceivePayloadAsync(budget, cancellationToken);
    }

    /// <summary>Sends a payload using ISO-TP segmentation and flow-control without awaiting a response.</summary>
    public Task SendAsync(byte[] payload, int? timeoutMs = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budget = timeoutMs ?? DefaultTimeoutMs;
        return SendPayloadAsync(payload, budget, cancellationToken);
    }

    /// <summary>Sends a payload using ISO-TP segmentation and flow-control.</summary>
    private async Task SendPayloadAsync(byte[] payload, int timeoutMs, CancellationToken cancellationToken)
    {
        if (payload.Length > IsoTpDecoder.MaxMessageLength)
            throw new ArgumentOutOfRangeException(nameof(payload), "ISO-TP payload exceeds 4095 bytes.");

        var frames = IsoTpEncoder.Encode(payload);
        if (frames.Count == 1)
        {
            await SendFrameAsync(frames[0], cancellationToken).ConfigureAwait(false);
            return;
        }

        // Send the first frame and wait for a CTS before each block of consecutive frames.
        await SendFrameAsync(frames[0], cancellationToken).ConfigureAwait(false);

        var nextFrameIndex = 1;
        while (nextFrameIndex < frames.Count)
        {
            var fc = await ReceiveFlowControlAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            var blockSize = fc.BlockSize == 0 ? int.MaxValue : fc.BlockSize;
            var toSend = Math.Min(blockSize, frames.Count - nextFrameIndex);
            var stMinMs = StMinToMilliseconds(fc.StMin);

            for (var i = 0; i < toSend; i++)
            {
                await SendFrameAsync(frames[nextFrameIndex + i], cancellationToken).ConfigureAwait(false);
                if (i < toSend - 1 && stMinMs > 0)
                    await Task.Delay(stMinMs, cancellationToken).ConfigureAwait(false);
            }

            nextFrameIndex += toSend;
        }
    }

    /// <summary>Receives a payload using ISO-TP reassembly and emits flow-control frames.</summary>
    private async Task<byte[]> ReceivePayloadAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var decoder = new IsoTpDecoder();
        var cfSinceLastFc = 0;

        while (true)
        {
            var frame = await ReceiveFrameWithTimeoutAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            var receivedBefore = decoder.Received;
            var result = decoder.Feed(frame);

            if (result is not null)
                return result;

            if (!decoder.IsReassembling)
                continue; // stray frame or single-frame not yet complete; keep waiting

            if (receivedBefore == 0)
            {
                // First frame just arrived: send CTS to start the transfer.
                await SendFlowControlAsync(0x30, FlowControlBlockSize, FlowControlStMin, cancellationToken).ConfigureAwait(false);
                cfSinceLastFc = 0;
            }
            else if (decoder.Received > receivedBefore)
            {
                // A consecutive frame arrived; issue another CTS when the block is full.
                cfSinceLastFc++;
                if (FlowControlBlockSize > 0 &&
                    cfSinceLastFc >= FlowControlBlockSize &&
                    decoder.Received < decoder.TotalLength)
                {
                    await SendFlowControlAsync(0x30, FlowControlBlockSize, FlowControlStMin, cancellationToken).ConfigureAwait(false);
                    cfSinceLastFc = 0;
                }
            }
        }
    }

    private async Task<FlowControl> ReceiveFlowControlAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);

        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException("ISO-TP flow-control timeout.");

            byte[] frame;
            try
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    linked.CancelAfter(remaining);
                    frame = await ReceiveFrameAsync(linked.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("ISO-TP flow-control timeout.");
            }

            if (frame.Length < 3 || (frame[0] >> 4) != 0x3)
                continue; // not a flow-control frame; ignore

            var flag = frame[0] & 0x0F;
            if (flag == 0x01) // Wait
            {
                // Brief pause then wait for another FC; bounded by the overall deadline.
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (flag == 0x02) // Overflow
                throw new InvalidOperationException("ISO-TP overflow: peer cannot receive the multi-frame message.");

            return new FlowControl { Flag = (byte)flag, BlockSize = frame[1], StMin = frame[2] };
        }
    }

    private async Task<byte[]> ReceiveFrameWithTimeoutAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeoutMs);
        try
        {
            return await ReceiveFrameAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ISO-TP response timeout.");
        }
    }

    private async Task SendFlowControlAsync(byte flag, byte blockSize, byte stMin, CancellationToken cancellationToken)
    {
        var frame = new byte[] { (byte)(0x30 | flag), blockSize, stMin };
        await SendFrameAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Converts an ISO 15765-2 STmin value to an approximate integer millisecond delay.
    /// 0x00-0x7F = 0-127 ms; 0xF1-0xF9 = 100-900 us (rounded up to 1 ms); otherwise 0.
    /// </summary>
    public static int StMinToMilliseconds(byte stMin)
    {
        if (stMin <= 0x7F)
            return stMin;
        if (stMin >= 0xF1 && stMin <= 0xF9)
            return 1;
        return 0;
    }

    private readonly record struct FlowControl(byte Flag, byte BlockSize, byte StMin);
}
