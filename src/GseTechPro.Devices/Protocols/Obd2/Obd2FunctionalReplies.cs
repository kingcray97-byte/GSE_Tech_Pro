namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// Collects the replies to one functionally addressed OBD-II request on CAN (ISO 15765-4: request
/// to 0x7DF, ECUs answer on 0x7E8–0x7EF). Only single-frame replies are taken, which covers the
/// short services this is used for (e.g. $04 clear: <c>44</c> or <c>7F 04 NRC</c>).
/// Timing per ISO 15765-4 / SAE J1979: an ECU answers within P2CAN (50 ms); an ECU that sends
/// "response pending" (<c>7F sid 78</c>) may take up to P2*CAN (5000 ms) more for its final answer.
/// </summary>
public sealed class Obd2FunctionalReplies
{
    public const uint FunctionalRequestId = 0x7DF;
    public const uint FirstResponseId = 0x7E8;
    public const uint LastResponseId = 0x7EF;

    /// <summary>P2CAN max (50 ms) plus margin for adapter latency.</summary>
    public static readonly TimeSpan AnswerWindow = TimeSpan.FromMilliseconds(150);

    /// <summary>P2*CAN max after a "response pending".</summary>
    public static readonly TimeSpan PendingWindow = TimeSpan.FromMilliseconds(5000);

    private readonly byte _service;
    private readonly Dictionary<uint, byte[]> _finals = new();
    private readonly Dictionary<uint, DateTime> _pendingUntil = new();
    private readonly DateTime _firstDeadline;

    public Obd2FunctionalReplies(byte service, DateTime sentAt)
    {
        _service = service;
        _firstDeadline = sentAt + AnswerWindow;
    }

    /// <summary>
    /// Offers one received CAN frame (id plus its 8 data bytes, PCI first). Frames that are not a
    /// single-frame reply to this request from 0x7E8–0x7EF are ignored.
    /// </summary>
    public void Add(uint canId, ReadOnlySpan<byte> data, DateTime receivedAt)
    {
        if (canId < FirstResponseId || canId > LastResponseId || data.Length < 2)
            return;
        var pci = data[0];
        var length = pci & 0x0F;
        if ((pci & 0xF0) != 0x00 || length == 0 || length > data.Length - 1)
            return;
        var payload = data.Slice(1, length).ToArray();

        var isReply = payload[0] == (byte)(_service + 0x40)
                      || (payload.Length >= 2 && payload[0] == 0x7F && payload[1] == _service);
        if (!isReply)
            return;

        if (payload.Length >= 3 && payload[0] == 0x7F && payload[2] == 0x78)
        {
            _pendingUntil[canId] = receivedAt + PendingWindow;
            return;
        }

        _pendingUntil.Remove(canId);
        _finals[canId] = payload;
    }

    /// <summary>When to stop listening: the answer window, extended while any ECU is pending.</summary>
    public DateTime Deadline =>
        _pendingUntil.Count == 0 ? _firstDeadline : _pendingUntil.Values.Max() > _firstDeadline ? _pendingUntil.Values.Max() : _firstDeadline;

    /// <summary>True once nothing is pending and the answer window has passed.</summary>
    public bool IsDone(DateTime now) => now >= Deadline;

    /// <summary>The final reply of every ECU that answered, by response id.</summary>
    public IReadOnlyList<Obd2Response> Responses =>
        _finals.OrderBy(f => f.Key).Select(f => new Obd2Response((byte)(f.Key & 0xFF), f.Value)).ToList();
}
