using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// OBD-II service $08, "request control of on-board system, test or component", per
/// <b>SAE J1979 / ISO 15031-5</b>. The request is <c>08 TID A B C D E</c> (data bytes $00 when the
/// test takes none). An ECU answers <c>48 TID ...</c> when it accepts the request, or
/// <c>7F 08 NRC</c> when it refuses.
/// <list type="bullet">
///   <item>TID $00 reply <c>48 00 A B C D</c>: bit 7 of A = TID $01 supported ... bit 0 of D = TID $20
///   (which itself only says TIDs $21–$40 are reported in a TID $20 request).</item>
///   <item>TID $01: evaporative system leak test. The ECU seals the EVAP system so an off-board
///   leak test can be run. When and for how long it stays sealed is set by the manufacturer.</item>
/// </list>
/// </summary>
public static class Obd2OnBoardTest
{
    public const byte Service = 0x08;
    public const byte PositiveResponse = 0x48;
    private const byte NegativeResponse = 0x7F;

    /// <summary>Builds <c>08 TID 00 00 00 00 00</c>: a single CAN frame (7 bytes), so it can go functionally.</summary>
    public static byte[] BuildRequest(byte testId) => new byte[] { Service, testId, 0x00, 0x00, 0x00, 0x00, 0x00 };

    /// <summary>
    /// Decodes each ECU's TID $00 reply into the test IDs $01–$1F it supports. Replies that are not
    /// <c>48 00 A B C D</c> (refusals included) are left out: those ECUs offer no service $08.
    /// </summary>
    public static OnBoardTestSupportReport DecodeSupport(IEnumerable<(string Ecu, byte[] Payload)> replies, bool isSimulated)
    {
        var ecus = new List<OnBoardTestSupport>();
        foreach (var (ecu, payload) in replies)
        {
            if (payload.Length < 6 || payload[0] != PositiveResponse || payload[1] != ObdOnBoardTestIds.SupportedTests)
                continue;

            var ids = new List<byte>();
            for (var i = 0; i < 32; i++)
            {
                var tid = (byte)(i + 1);
                if (tid % 0x20 == 0)
                    continue; // $20 = "more TIDs supported", not a test
                if ((payload[2 + i / 8] & (0x80 >> (i % 8))) != 0)
                    ids.Add(tid);
            }

            ecus.Add(new OnBoardTestSupport { Ecu = ecu, TestIds = ids });
        }

        return new OnBoardTestSupportReport { Ecus = ecus, IsSimulated = isSimulated };
    }

    /// <summary>
    /// Turns each ECU's final reply to <c>08 TID ...</c> into an accepted / refused answer.
    /// A "response pending" (<c>7F 08 78</c>) is not an answer; the link waits past it.
    /// </summary>
    public static OnBoardTestResult Evaluate(byte testId, IEnumerable<(string Ecu, byte[] Payload)> replies, bool isSimulated)
    {
        var answers = new List<OnBoardTestEcuReply>();
        foreach (var (ecu, payload) in replies)
        {
            if (payload.Length >= 2 && payload[0] == PositiveResponse && payload[1] == testId)
            {
                answers.Add(new OnBoardTestEcuReply
                {
                    Ecu = ecu,
                    Accepted = true,
                    Detail = $"Accepted {ObdOnBoardTestIds.Name(testId)} (48 {testId:X2}).",
                });
            }
            else if (payload.Length >= 3 && payload[0] == NegativeResponse && payload[1] == Service
                     && payload[2] != UdsNrc.RequestCorrectlyReceivedResponsePending)
            {
                var nrc = payload[2];
                answers.Add(new OnBoardTestEcuReply
                {
                    Ecu = ecu,
                    Accepted = false,
                    NegativeResponseCode = nrc,
                    Detail = $"Refused: 7F 08 {nrc:X2} ({UdsNrc.GetName(nrc) ?? "unknown reason"}).{RefusalHint(nrc)}",
                });
            }
        }

        return new OnBoardTestResult { TestId = testId, Replies = answers, IsSimulated = isSimulated };
    }

    private static string RefusalHint(byte nrc) => nrc switch
    {
        UdsNrc.ConditionsNotCorrect =>
            " The ECU's enable conditions for this test are not met. Check the manufacturer's procedure for the required conditions (for example engine off with ignition on).",
        UdsNrc.ServiceNotSupported or UdsNrc.SubFunctionNotSupported or UdsNrc.RequestOutOfRange =>
            " This ECU does not support the test.",
        _ => "",
    };
}
