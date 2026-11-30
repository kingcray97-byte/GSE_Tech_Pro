using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.IsoTp;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>
/// Software ISO 15765-2 transceiver over a raw J2534 CAN channel, shared by the J2534 adapter and
/// raw channel. Two details matter on real vehicles:
/// <list type="bullet">
/// <item>Every frame is padded to 8 bytes. ISO 15765-4 (OBD on CAN) uses a fixed DLC of 8, and many
/// ECUs ignore shorter frames, including a short flow-control frame.</item>
/// <item>Frames are read one at a time. Asking the driver for several messages makes it wait out
/// the read timeout when fewer arrive, and the ECU stops sending a multi-frame reply (the VIN) if
/// our flow-control frame is late (N_Bs).</item>
/// </list>
/// </summary>
internal sealed class J2534IsoTpTransceiver : IsoTpSoftwareTransceiver
{
    /// <summary>How long one driver read blocks; it returns as soon as a frame arrives.</summary>
    private const uint ReadTimeoutMs = 20;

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
        // SAE J2534-1 §7.2.3.1: big-endian CAN id in Data[0..3], then the 8-byte padded frame.
        message.DataSize = (uint)(CanFraming.IdByteCount + CanFraming.ClassicFrameLength);
        CanFraming.WriteId(_requestId, message.Data.AsSpan(0, CanFraming.IdByteCount));
        CanFraming.PadToClassicFrame(frame.Span).CopyTo(message.Data.AsSpan(CanFraming.IdByteCount));
        _passThru.WriteMessages(_channelId, new[] { message }, 1000);
        return Task.CompletedTask;
    }

    protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var message in _passThru.ReadMessages(_channelId, 1, ReadTimeoutMs))
            {
                if (!IsBusData(message) || message.DataSize < CanFraming.IdByteCount)
                    continue;
                var id = CanFraming.ReadId(message.Data.AsSpan(0, CanFraming.IdByteCount));
                if (id != _responseId)
                    continue;
                var length = (int)message.DataSize - CanFraming.IdByteCount;
                return message.Data.AsSpan(CanFraming.IdByteCount, length).ToArray();
            }

            await Task.Yield();
        }
    }

    /// <summary>False for loopback echoes and transmit confirmations, which are not bus data.</summary>
    internal static bool IsBusData(in PassThruMsg message) =>
        (message.RxStatus & (J2534RxStatus.TxMsgType | J2534RxStatus.TxDone)) == 0;
}
