using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// Checks the replies to an OBD-II clear (service $04, SAE J1979 / ISO 15031-5). A clear has only
/// worked when an ECU answers the positive response <c>44</c>. An ECU may refuse with
/// <c>7F 04 NRC</c>, typically <c>22</c> (conditions not correct) while the engine is running.
/// A "response pending" (<c>7F 04 78</c>) is not an answer; the link waits past it.
/// </summary>
public static class Obd2ClearResult
{
    private const byte PositiveResponse = 0x44;
    private const byte NegativeResponse = 0x7F;

    /// <summary>
    /// Returns null when every answering ECU accepted the clear, otherwise a message for the
    /// technician saying the codes were not (all) cleared and why.
    /// </summary>
    public static string? Evaluate(IReadOnlyList<(string Ecu, byte[] Payload)> replies)
    {
        if (replies.Count == 0)
            return "No ECU answered the clear request (service $04). The codes were not cleared.";

        var accepted = replies.Where(r => r.Payload.Length >= 1 && r.Payload[0] == PositiveResponse).Select(r => r.Ecu).ToList();
        var refusals = replies
            .Where(r => r.Payload.Length >= 3 && r.Payload[0] == NegativeResponse && r.Payload[1] == Obd2Decoder.Mode04
                        && r.Payload[2] != UdsNrc.RequestCorrectlyReceivedResponsePending)
            .Select(r => (r.Ecu, Nrc: r.Payload[2]))
            .ToList();

        if (refusals.Count == 0 && accepted.Count > 0)
            return null;

        if (refusals.Count == 0)
            return "The ECU did not confirm the clear (no 44 reply to service $04). The codes may not have been cleared.";

        var detail = string.Join("; ", refusals.Select(r =>
            $"{r.Ecu} answered 7F 04 {r.Nrc:X2} ({UdsNrc.GetName(r.Nrc) ?? "unknown reason"})"));
        var hint = refusals.Any(r => r.Nrc == UdsNrc.ConditionsNotCorrect)
            ? " Many ECUs refuse a clear while the engine is running: turn the engine off, leave the ignition on, and try again."
            : "";
        var scope = accepted.Count > 0
            ? $" {string.Join(", ", accepted)} cleared; the others did not."
            : " The codes were not cleared.";
        return $"The vehicle refused the clear: {detail}.{scope}{hint}";
    }
}
