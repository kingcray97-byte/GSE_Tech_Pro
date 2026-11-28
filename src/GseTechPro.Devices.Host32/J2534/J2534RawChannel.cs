using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.IsoTp;
using GseTechPro.Devices.RawChannels;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>
/// Raw diagnostic channel over a J2534 pass-thru device. This implementation uses the software
/// ISO-TP segmenter/reassembler over raw CAN frames, which is simulator-testable and safe against
/// any J2534 device. A future path can open <see cref="J2534Protocol.Iso15765"/> directly and use
/// the device's native ISO 15765 flow control when real hardware confirms the behavior.
///
/// This channel is read-only by construction and has no enable knob: only whitelisted read-only
/// UDS/OBD2 services (<see cref="UdsPolicy.Classify"/>) reach the bus; state-changing and unknown
/// services get a <c>policyRefused</c> negative response because the four safety-gate inputs never
/// reach the 32-bit host. Only the simulator channel has an explicit opt-in, and its responses are
/// flagged simulated.
/// </summary>
public sealed class J2534RawChannel : IRawDiagnosticChannel
{
    private static readonly ProtocolType[] Supported = { ProtocolType.UDS, ProtocolType.OBD2, ProtocolType.J1939 };

    private readonly J2534PassThru _passThru;
    private readonly uint _channelId;
    private readonly bool _isExtended;
    private readonly uint _requestId;
    private readonly uint _responseId;

    public J2534RawChannel(J2534PassThru passThru, uint channelId, uint requestId, uint responseId, bool isExtended)
    {
        _passThru = passThru;
        _channelId = channelId;
        _requestId = requestId;
        _responseId = responseId;
        _isExtended = isExtended;
    }

    public IReadOnlyList<ProtocolType> SupportedProtocols => Supported;

    public bool IsSimulated => false;

    public Task<DiagnosticChannelHandle> OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!RawRequestGuard.IsUdsOrObd2(addressing.Protocol))
            throw new NotSupportedException($"Protocol '{addressing.Protocol}' is not supported by the J2534 raw channel.");

        return Task.FromResult(new DiagnosticChannelHandle
        {
            ChannelId = Guid.NewGuid().ToString("N"),
            DeviceId = "",
            Protocol = addressing.Protocol,
            IsSimulated = false,
        });
    }

    public async Task<RawDiagnosticResponse> SendRequestAsync(DiagnosticChannelHandle channel, byte[] payload, int timeoutMs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Every channel this class opens is UDS or OBD2 (see OpenChannelAsync), so the guard applies
        // regardless of what the caller put in the handle. It runs before any bus access.
        var refusal = RawRequestGuard.TryRefuse(ProtocolType.UDS, payload, isSimulated: false);
        if (refusal is not null)
            return refusal;

        var transceiver = new J2534IsoTpTransceiver(_passThru, _channelId, _requestId, _responseId, _isExtended);
        var client = new Protocols.Uds.UdsRawClient(transceiver, isSimulated: false);
        return await client.RequestAsync(payload, timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <summary>
    /// ISO-TP transceiver backed by J2534 CAN read/write. Uses the software segmenter so it works
    /// with any J2534 device; native ISO 15765 support is reserved for hardware-verified refinement.
    /// </summary>
    private sealed class J2534IsoTpTransceiver : IsoTpSoftwareTransceiver
    {
        private readonly J2534PassThru _passThru;
        private readonly uint _channelId;
        private readonly uint _requestId;
        private readonly uint _responseId;
        private readonly uint _txFlags;

        public J2534IsoTpTransceiver(J2534PassThru passThru, uint channelId, uint requestId, uint responseId, bool isExtended)
        {
            _passThru = passThru;
            _channelId = channelId;
            _requestId = requestId;
            _responseId = responseId;
            _txFlags = isExtended ? J2534TxFlags.Can29BitId : 0u;
        }

        protected override Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            var message = PassThruMsg.Create();
            message.ProtocolID = J2534Protocol.Can;
            message.TxFlags = _txFlags;
            message.DataSize = (uint)(CanFraming.IdByteCount + frame.Length);
            CanFraming.WriteId(_requestId, message.Data.AsSpan(0, CanFraming.IdByteCount));
            frame.Span.CopyTo(message.Data.AsSpan(CanFraming.IdByteCount));
            _passThru.WriteMessages(_channelId, new[] { message }, 1000);
            return Task.CompletedTask;
        }

        protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var messages = _passThru.ReadMessages(_channelId, 8, 100);
                foreach (var message in messages)
                {
                    if (message.DataSize < CanFraming.IdByteCount)
                        continue;
                    var id = CanFraming.ReadId(message.Data.AsSpan(0, CanFraming.IdByteCount));
                    if (id != _responseId)
                        continue;
                    var length = (int)message.DataSize - CanFraming.IdByteCount;
                    var payload = new byte[length];
                    message.Data.AsSpan(CanFraming.IdByteCount, length).CopyTo(payload);
                    return payload;
                }

                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
