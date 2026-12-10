using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Obd2;
using GseTechPro.Devices.Protocols.Uds;

namespace GseTechPro.Devices.Simulator;

/// <summary>
/// A single UDS DTC that can be injected into <see cref="AllisonSimEcu"/>. The display code (e.g.
/// <c>C1312</c>) is encoded to the 3-byte ISO 14229-1 DTC representation on the wire.
/// </summary>
public sealed record SimulatedUdsDtc(string Code, byte Status);

/// <summary>
/// A single J1939 DTC that can be injected into <see cref="AllisonSimEcu"/> for DM1/DM2 responses.
/// </summary>
public sealed record SimulatedJ1939Dtc(int Spn, int Fmi);

/// <summary>
/// SIMULATED Allison transmission ECU fixture ("TCM", id "allison-sim"). All values are demo data
/// used to exercise the raw-request path on the simulator before real hardware is available.
/// Nothing here is a real specification value; codes and DIDs are clearly marked simulated.
///
/// The UDS and J1939 DTC lists are injectable for end-to-end package tests (e.g. verifying that a
/// real Allison display code like <c>C1312</c> round-trips through the codec). When no list is
/// supplied, the fixture falls back to obviously-placeholder codes so existing tests stay stable.
///
/// Supports:
/// <list type="bullet">
/// <item>UDS 0x19/0x02 ReadDTCInformation (injectable via <see cref="SimulatedUdsDtc"/>).</item>
/// <item>UDS 0x22 ReadDataByIdentifier for two simulated DIDs (0x0100, 0x0101).</item>
/// <item>UDS 0x14 ClearDiagnosticInformation when the policy gate allows it.</item>
/// <item>J1939 PGN 59904 request for DM1/DM2/DM3/DM11 (injectable via <see cref="SimulatedJ1939Dtc"/>).</item>
/// </list>
/// </summary>
public sealed class AllisonSimEcu
{
    public const string EcuId = "allison-sim";
    public const string DisplayName = "Allison TCM (SIMULATED)";

    /// <summary>
    /// SIMULATED demo DTC set for the app's "Allison transmission simulator" adapter. The first four
    /// display codes exist in the Allison OEM package so its descriptions can be seen in the UI;
    /// C1399 is deliberately NOT in the package to show the "no description in package" path.
    /// These are demo readings, not a claim about any real fault history.
    /// </summary>
    public static IReadOnlyList<SimulatedUdsDtc> DemoDtcs { get; } = new[]
    {
        new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
        new SimulatedUdsDtc("C1313", UdsDtcStatus.PendingDtc),
        new SimulatedUdsDtc("P0712", UdsDtcStatus.ConfirmedDtc),
        new SimulatedUdsDtc("P0713", 0x00),
        new SimulatedUdsDtc("C1399", 0x00),
    };

    /// <summary>Simulated DID that returns a deterministic value.</summary>
    public const ushort Did0100 = 0x0100;

    /// <summary>Simulated DID that returns one 0x78 response-pending before the real value.</summary>
    public const ushort Did0101 = 0x0101;

    private readonly IReadOnlyList<SimulatedUdsDtc> _udsDtcs;
    private readonly IReadOnlyList<SimulatedJ1939Dtc> _j1939ActiveDtcs;
    private readonly IReadOnlyList<SimulatedJ1939Dtc> _j1939StoredDtcs;

    private bool _did0101PendingSent;
    private bool _dtcsCleared;
    private bool _j1939Dm2Cleared;

    /// <summary>
    /// Creates the simulated Allison ECU fixture. Pass <see langword="null"/> for any list to use
    /// the default placeholder DTCs.
    /// </summary>
    public AllisonSimEcu(
        IReadOnlyList<SimulatedUdsDtc>? udsDtcs = null,
        IReadOnlyList<SimulatedJ1939Dtc>? j1939ActiveDtcs = null,
        IReadOnlyList<SimulatedJ1939Dtc>? j1939StoredDtcs = null)
    {
        _udsDtcs = udsDtcs ?? UdsDtcs;
        _j1939ActiveDtcs = j1939ActiveDtcs ?? J1939ActiveDtcs;
        _j1939StoredDtcs = j1939StoredDtcs ?? J1939StoredDtcs;
    }

    /// <summary>Handles a UDS request payload and returns a UDS response payload.</summary>
    public byte[] HandleUdsRequest(ReadOnlySpan<byte> request)
    {
        if (request.Length == 0)
            return Negative(0, UdsNrc.IncorrectMessageLengthOrInvalidFormat);

        var sid = request[0];
        switch (sid)
        {
            case UdsServices.ReadDtcInformation:
                return HandleReadDtcInformation(request);

            case UdsServices.ReadDataByIdentifier:
                return HandleReadDataByIdentifier(request);

            case UdsServices.ClearDiagnosticInformation:
                return HandleClearDiagnosticInformation();

            case UdsServices.DiagnosticSessionControl:
            case UdsServices.TesterPresent:
                // Read-only services: echo positive response with the subfunction byte.
                if (request.Length < 2)
                    return Negative(sid, UdsNrc.IncorrectMessageLengthOrInvalidFormat);
                var positive = new byte[request.Length];
                positive[0] = (byte)(sid + 0x40);
                request.Slice(1).CopyTo(positive.AsSpan(1));
                return positive;

            // State-changing test services (Onboard Test page). They only reach this ECU when the policy gate
            // passed and the simulator knob is on for the channel. The simulator accepts any identifier: it
            // shows the request/answer flow, not what a real module would do with that identifier.
            case UdsServices.InputOutputControlByIdentifier:
                // 2F DID-hi DID-lo option [state] -> 6F DID-hi DID-lo option [state]
                return request.Length < 4
                    ? Negative(sid, UdsNrc.IncorrectMessageLengthOrInvalidFormat)
                    : EchoPositive(request);

            case UdsServices.RoutineControl:
                // 31 sub RID-hi RID-lo [options] -> 71 sub RID-hi RID-lo
                if (request.Length < 4)
                    return Negative(sid, UdsNrc.IncorrectMessageLengthOrInvalidFormat);
                if (request[1] is < 0x01 or > 0x03)
                    return Negative(sid, UdsNrc.SubFunctionNotSupported);
                return EchoPositive(request[..4]);

            case UdsServices.EcuReset:
                // 11 type -> 51 type
                return request.Length < 2
                    ? Negative(sid, UdsNrc.IncorrectMessageLengthOrInvalidFormat)
                    : EchoPositive(request[..2]);

            case UdsServices.WriteDataByIdentifier:
                // 2E DID-hi DID-lo data -> 6E DID-hi DID-lo
                return request.Length < 4
                    ? Negative(sid, UdsNrc.IncorrectMessageLengthOrInvalidFormat)
                    : EchoPositive(request[..3]);

            default:
                return Negative(sid, UdsNrc.ServiceNotSupported);
        }
    }

    /// <summary>Positive response: the request with SID + 0x40.</summary>
    private static byte[] EchoPositive(ReadOnlySpan<byte> request)
    {
        var positive = request.ToArray();
        positive[0] = (byte)(positive[0] + 0x40);
        return positive;
    }

    /// <summary>
    /// Handles a J1939 request payload. A 3-byte payload is interpreted as a PGN request
    /// (little-endian); a DM11-shaped payload clears active DTCs when allowed.
    /// </summary>
    public byte[]? HandleJ1939Request(ReadOnlySpan<byte> payload, bool allowStateChanging)
    {
        if (payload.Length == 3)
        {
            var pgn = (uint)(payload[0] | (payload[1] << 8) | (payload[2] << 16));
            switch (pgn)
            {
                case J1939Pgn.Dm1:
                    return BuildDm1();
                case J1939Pgn.Dm2:
                    return _j1939Dm2Cleared ? BuildEmptyDm(true) : BuildDm2();
                case J1939Pgn.Dm3:
                    if (!allowStateChanging)
                        return null; // no response = negative acknowledgement
                    _j1939Dm2Cleared = true;
                    return BuildEmptyDm(true);
                case J1939Pgn.Dm11:
                    if (!allowStateChanging)
                        return null;
                    _dtcsCleared = true;
                    return BuildEmptyDm(false);
            }
        }

        return null;
    }

    private byte[] HandleReadDtcInformation(ReadOnlySpan<byte> request)
    {
        if (request.Length < 2)
            return Negative(UdsServices.ReadDtcInformation, UdsNrc.IncorrectMessageLengthOrInvalidFormat);

        var subfunction = request[1];
        if (subfunction != UdsService.SubfunctionReportDtcByStatusMask)
            return Negative(UdsServices.ReadDtcInformation, UdsNrc.SubFunctionNotSupported);

        var dtcs = _dtcsCleared ? Array.Empty<SimulatedUdsDtc>() : _udsDtcs;
        using var buffer = new MemoryStream();
        buffer.WriteByte(UdsService.ReadDtcInformationResponse); // 0x59
        buffer.WriteByte(subfunction);                           // 0x02
        buffer.WriteByte(0xFF);                                  // statusAvailabilityMask
        buffer.WriteByte(UdsDtcCodec.FormatIso14229);            // 3-byte UDS DTC format

        foreach (var (code, status) in dtcs)
        {
            var (high, middle, low) = UdsDtcCodec.Encode3Byte(code);
            buffer.WriteByte(high);
            buffer.WriteByte(middle);
            buffer.WriteByte(low);
            buffer.WriteByte(status);
        }

        return buffer.ToArray();
    }

    private byte[] HandleReadDataByIdentifier(ReadOnlySpan<byte> request)
    {
        if (request.Length != 3)
            return Negative(UdsServices.ReadDataByIdentifier, UdsNrc.IncorrectMessageLengthOrInvalidFormat);

        var did = (ushort)((request[1] << 8) | request[2]);
        switch (did)
        {
            case Did0100:
            {
                // Simulated value: 0xAB 0xCD 0xEF (placeholder, not a real spec).
                return new byte[] { 0x62, (byte)(did >> 8), (byte)(did & 0xFF), 0xAB, 0xCD, 0xEF };
            }
            case Did0101:
            {
                if (!_did0101PendingSent)
                {
                    _did0101PendingSent = true;
                    return Negative(UdsServices.ReadDataByIdentifier, UdsNrc.RequestCorrectlyReceivedResponsePending);
                }
                return new byte[] { 0x62, (byte)(did >> 8), (byte)(did & 0xFF), 0x01, 0x02, 0x03, 0x04 };
            }
            default:
                return Negative(UdsServices.ReadDataByIdentifier, UdsNrc.RequestOutOfRange);
        }
    }

    private byte[] HandleClearDiagnosticInformation()
    {
        _dtcsCleared = true;
        return new byte[] { UdsService.ClearDiagnosticInformationResponse }; // 0x54
    }

    private static byte[] Negative(byte serviceId, byte nrc) => new[] { (byte)0x7F, serviceId, nrc };

    private byte[] BuildDm1()
    {
        var dtcs = _dtcsCleared ? Array.Empty<SimulatedJ1939Dtc>() : _j1939ActiveDtcs;
        return BuildDmMessage(dtcs);
    }

    private byte[] BuildDm2()
    {
        var dtcs = _j1939Dm2Cleared ? Array.Empty<SimulatedJ1939Dtc>() : _j1939StoredDtcs;
        return BuildDmMessage(dtcs);
    }

    private static byte[] BuildEmptyDm(bool previouslyActive)
    {
        // Two lamp-status bytes + no DTCs.
        return new byte[] { 0x00, 0x00 };
    }

    private static byte[] BuildDmMessage(IReadOnlyList<SimulatedJ1939Dtc> dtcs)
    {
        using var buffer = new MemoryStream();
        buffer.WriteByte(0x00); // lamp status byte 1
        buffer.WriteByte(0x00); // lamp status byte 2
        foreach (var (spn, fmi) in dtcs)
        {
            var encoded = J1939DtcCodec.Encode(spn, fmi, occurrenceCount: 1, conversionMethod: false);
            buffer.Write(encoded, 0, encoded.Length);
        }
        return buffer.ToArray();
    }

    /// <summary>Default UDS DTCs used by the simulator fixture. Codes are placeholders marked simulated.</summary>
    public static readonly IReadOnlyList<SimulatedUdsDtc> UdsDtcs = new[]
    {
        new SimulatedUdsDtc("U0001", 0x08), // confirmedDTC -> Active
        new SimulatedUdsDtc("U0002", 0x04), // pendingDTC -> Pending
        new SimulatedUdsDtc("U0003", 0x00), // none -> Stored
    };

    /// <summary>Default J1939 active DTCs used by the simulator fixture. SPNs are placeholders.</summary>
    public static readonly IReadOnlyList<SimulatedJ1939Dtc> J1939ActiveDtcs = new[]
    {
        new SimulatedJ1939Dtc(99999, 31), // clearly simulated placeholder SPN
        new SimulatedJ1939Dtc(99998, 2),
    };

    /// <summary>Default J1939 stored/previously-active DTCs used by the simulator fixture.</summary>
    public static readonly IReadOnlyList<SimulatedJ1939Dtc> J1939StoredDtcs = new[]
    {
        new SimulatedJ1939Dtc(99997, 4),
    };
}
