using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.Obd2;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>
/// One OBD-II physical layer on an open J2534 channel. The adapter detects which one the vehicle
/// uses at connect time and then sends every J1979 request through it.
/// </summary>
internal abstract class J2534ObdLink
{
    /// <summary>J1979 negative response code "response pending": the ECU answers later.</summary>
    protected const byte ResponsePending = 0x78;

    protected J2534ObdLink(J2534PassThru passThru, uint channelId)
    {
        PassThru = passThru;
        ChannelId = channelId;
    }

    protected J2534PassThru PassThru { get; }

    public uint ChannelId { get; }

    /// <summary>Human-readable name for logs and messages, e.g. "J1850 PWM".</summary>
    public abstract string Name { get; }

    /// <summary>True for ISO 15765 (CAN), whose mode $03 replies carry a DTC count byte.</summary>
    public abstract bool IsCan { get; }

    /// <summary>Sends a J1979 request and returns every ECU reply (empty on no answer).</summary>
    public abstract Task<IReadOnlyList<Obd2Response>> RequestAsync(byte[] request, CancellationToken cancellationToken);

    /// <summary>
    /// Sends a J1979 request to every OBD ECU (functional addressing) and returns each final reply.
    /// Header-framed links already address requests functionally, so by default this is
    /// <see cref="RequestAsync"/>.
    /// </summary>
    public virtual Task<IReadOnlyList<Obd2Response>> RequestFunctionalAsync(byte[] request, CancellationToken cancellationToken) =>
        RequestAsync(request, cancellationToken);

    protected static bool IsResponsePending(byte[] payload, byte service) =>
        payload.Length >= 3 && payload[0] == 0x7F && payload[1] == service && payload[2] == ResponsePending;
}

/// <summary>OBD-II on CAN (ISO 15765-4): 11-bit ids, engine ECU at 0x7E0/0x7E8, software ISO-TP.</summary>
internal sealed class J2534CanObdLink : J2534ObdLink
{
    public const uint RequestCanId = 0x7E0;
    public const uint ResponseCanId = 0x7E8;

    public J2534CanObdLink(J2534PassThru passThru, uint channelId) : base(passThru, channelId)
    {
    }

    public override string Name => "CAN (ISO 15765)";

    public override Task<IReadOnlyList<Obd2Response>> RequestFunctionalAsync(byte[] request, CancellationToken cancellationToken) =>
        J2534CanFunctional.RequestAsync(PassThru, ChannelId, request, cancellationToken);

    public override bool IsCan => true;

    public override async Task<IReadOnlyList<Obd2Response>> RequestAsync(byte[] request, CancellationToken cancellationToken)
    {
        var transceiver = new J2534IsoTpTransceiver(PassThru, ChannelId, RequestCanId, ResponseCanId, isExtended: false);
        try
        {
            var payload = await transceiver.SendAndReceiveAsync(request, 1000, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < 10 && IsResponsePending(payload, request[0]); i++)
                payload = await transceiver.ReceiveAsync(5000, cancellationToken).ConfigureAwait(false);
            return new[] { new Obd2Response((byte)(ResponseCanId & 0xFF), payload) };
        }
        catch (TimeoutException)
        {
            return Array.Empty<Obd2Response>();
        }
    }
}

internal static class J2534CanFunctional
{
    /// <summary>
    /// ISO 15765-4 functional request: one single frame to 0x7DF, then every single-frame reply
    /// from 0x7E8–0x7EF, waiting past "response pending" (see <see cref="Obd2FunctionalReplies"/>).
    /// </summary>
    public static async Task<IReadOnlyList<Obd2Response>> RequestAsync(J2534PassThru passThru, uint channelId, byte[] request, CancellationToken cancellationToken)
    {
        if (request.Length is 0 or > 7)
            throw new ArgumentOutOfRangeException(nameof(request), request.Length, "A functional OBD request is a single frame of 1–7 bytes.");

        var frame = new byte[1 + request.Length];
        frame[0] = (byte)request.Length;
        request.CopyTo(frame, 1);
        var message = PassThruMsg.Create();
        message.ProtocolID = J2534Protocol.Can;
        message.DataSize = (uint)(CanFraming.IdByteCount + CanFraming.ClassicFrameLength);
        CanFraming.WriteId(Obd2FunctionalReplies.FunctionalRequestId, message.Data.AsSpan(0, CanFraming.IdByteCount));
        CanFraming.PadToClassicFrame(frame).CopyTo(message.Data.AsSpan(CanFraming.IdByteCount));

        passThru.TryClearReceiveBuffer(channelId);
        passThru.WriteMessages(channelId, new[] { message }, 1000);
        var replies = new Obd2FunctionalReplies(request[0], DateTime.UtcNow);
        while (!replies.IsDone(DateTime.UtcNow))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var received in passThru.ReadMessages(channelId, 1, 20))
            {
                if (!J2534IsoTpTransceiver.IsBusData(received) || received.DataSize < CanFraming.IdByteCount)
                    continue;
                var id = CanFraming.ReadId(received.Data.AsSpan(0, CanFraming.IdByteCount));
                var length = (int)received.DataSize - CanFraming.IdByteCount;
                replies.Add(id, received.Data.AsSpan(CanFraming.IdByteCount, length), DateTime.UtcNow);
            }

            await Task.Yield();
        }

        return replies.Responses;
    }
}

/// <summary>
/// OBD-II on a header-framed, non-CAN protocol: SAE J1850 PWM/VPW, ISO 9141-2 or ISO 14230-4
/// (KWP2000). Requests go to the functional OBD address; every ECU that answers is collected until
/// the bus has been quiet for a short while (J1979 allows up to 100 ms between replies).
/// K-line ECUs end the session after P3max (5 s) without a request, so a K-line link is given a
/// re-initialise action that runs before a request when the link has been idle too long.
/// </summary>
internal sealed class J2534HeaderObdLink : J2534ObdLink
{
    private static readonly TimeSpan FirstReplyTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan QuietAfterReply = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Re-wake a K-line session idle this long: safely under the ECU's 5 s P3max.</summary>
    public static readonly TimeSpan KLineIdleLimit = TimeSpan.FromSeconds(4);

    private readonly IObdFrameCodec _codec;
    private readonly uint _protocolId;
    private readonly Action? _reinitialize;
    private DateTime _lastActivity = DateTime.UtcNow;

    /// <param name="reinitialize">K-line only: wakes the ECUs again (5-baud or fast init).</param>
    public J2534HeaderObdLink(J2534PassThru passThru, uint channelId, uint protocolId, IObdFrameCodec codec, Action? reinitialize = null)
        : base(passThru, channelId)
    {
        _protocolId = protocolId;
        _codec = codec;
        _reinitialize = reinitialize;
    }

    public override string Name => _codec.Name;

    public override bool IsCan => false;

    public override Task<IReadOnlyList<Obd2Response>> RequestAsync(byte[] request, CancellationToken cancellationToken)
    {
        if (_reinitialize is not null && DateTime.UtcNow - _lastActivity > KLineIdleLimit)
            _reinitialize();

        PassThru.TryClearReceiveBuffer(ChannelId);

        var message = PassThruMsg.Create();
        message.ProtocolID = _protocolId;
        var frame = _codec.BuildRequest(request);
        frame.CopyTo(message.Data, 0);
        message.DataSize = (uint)frame.Length;
        PassThru.WriteMessages(ChannelId, new[] { message }, 500);
        _lastActivity = DateTime.UtcNow;

        var replies = new List<Obd2Response>();
        var deadline = DateTime.UtcNow + FirstReplyTimeout;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            foreach (var rx in PassThru.ReadMessages(ChannelId, 4, 20))
            {
                if (!J2534IsoTpTransceiver.IsBusData(rx) || !_codec.TryParseResponse(FrameBytes(rx), out var reply))
                    continue;
                if (!J1850Obd.Answers(request, reply.Payload))
                    continue;

                if (IsResponsePending(reply.Payload, request[0]))
                {
                    deadline = DateTime.UtcNow + PendingTimeout;
                    continue;
                }

                replies.Add(reply);
                deadline = DateTime.UtcNow + QuietAfterReply;
            }
        }

        _lastActivity = DateTime.UtcNow;
        return Task.FromResult<IReadOnlyList<Obd2Response>>(replies);
    }

    /// <summary>Header + data of a received message, without the checksum/CRC/IFR extra data.</summary>
    internal static ReadOnlySpan<byte> FrameBytes(in PassThruMsg rx)
    {
        var size = (int)Math.Min(rx.DataSize, (uint)rx.Data.Length);
        // ExtraDataIndex marks where the checksum/CRC/IFR begin (J2534-1 §7.3.5); 0 means none reported.
        if (rx.ExtraDataIndex > 0 && rx.ExtraDataIndex < size)
            size = (int)rx.ExtraDataIndex;
        return rx.Data.AsSpan(0, size);
    }
}
