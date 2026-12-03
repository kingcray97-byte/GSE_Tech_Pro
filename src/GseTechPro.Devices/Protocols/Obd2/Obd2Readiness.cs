using GseTechPro.Core.Contracts;
using GseTechPro.Core.Models;

namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// Decodes OBD-II readiness, service $01 PID $01 ("monitor status since DTCs cleared"), per
/// <b>SAE J1979 / ISO 15031-5</b>. The reply is <c>41 01 A B C D</c>:
/// <list type="bullet">
///   <item>A: bit 7 = MIL commanded on, bits 0–6 = number of emission-related DTCs.</item>
///   <item>B: bits 0–2 = misfire / fuel system / comprehensive component monitor supported,
///   bit 3 = compression ignition, bits 4–6 = the same three monitors not complete.</item>
///   <item>C: non-continuous monitors supported, D: the same monitors not complete. Their meaning
///   depends on B bit 3 (spark or compression ignition).</item>
/// </list>
/// Only monitors the ECU marks as supported are returned; nothing is assumed about the rest.
/// </summary>
public static class Obd2Readiness
{
    public const byte Pid = 0x01;

    private static readonly string[] ContinuousNames =
    {
        "Misfire Monitor",
        "Fuel System Monitor",
        "Comprehensive Component Monitor",
    };

    private static readonly string?[] SparkNames =
    {
        "Catalyst Monitor",
        "Heated Catalyst Monitor",
        "Evaporative System Monitor",
        "Secondary Air System Monitor",
        "A/C System Refrigerant Monitor",
        "Oxygen Sensor Monitor",
        "Oxygen Sensor Heater Monitor",
        "EGR / VVT System Monitor",
    };

    private static readonly string?[] CompressionNames =
    {
        "NMHC Catalyst Monitor",
        "NOx / SCR Aftertreatment Monitor",
        null, // reserved
        "Boost Pressure System Monitor",
        null, // reserved
        "Exhaust Gas Sensor Monitor",
        "PM Filter Monitor",
        "EGR / VVT System Monitor",
    };

    /// <summary>One ECU's decoded PID $01.</summary>
    public sealed record EcuReadiness(bool MilOn, int DtcCount, bool CompressionIgnition, IReadOnlyList<ReadinessMonitorStatus> Monitors);

    /// <summary>
    /// Decodes a <c>41 01 A B C D</c> reply from <paramref name="ecu"/>, or returns null when the
    /// payload is not a PID $01 reply.
    /// </summary>
    public static EcuReadiness? Decode(ReadOnlySpan<byte> response, string ecu)
    {
        if (response.Length < 6 || response[0] != Obd2Decoder.ResponseService(Obd2Decoder.Mode01) || response[1] != Pid)
            return null;

        byte a = response[2], b = response[3], c = response[4], d = response[5];
        var compression = (b & 0x08) != 0;
        var monitors = new List<ReadinessMonitorStatus>();

        for (var bit = 0; bit < 3; bit++)
        {
            if ((b & (1 << bit)) == 0)
                continue;
            monitors.Add(new ReadinessMonitorStatus
            {
                Ecu = ecu,
                Name = ContinuousNames[bit],
                IsContinuous = true,
                IsComplete = (b & (1 << (bit + 4))) == 0,
            });
        }

        var names = compression ? CompressionNames : SparkNames;
        for (var bit = 0; bit < 8; bit++)
        {
            if ((c & (1 << bit)) == 0 || names[bit] is not { } name)
                continue;
            monitors.Add(new ReadinessMonitorStatus
            {
                Ecu = ecu,
                Name = name,
                IsContinuous = false,
                IsComplete = (d & (1 << bit)) == 0,
            });
        }

        return new EcuReadiness((a & 0x80) != 0, a & 0x7F, compression, monitors);
    }

    /// <summary>
    /// Builds one report from every PID $01 reply, or null when none decoded. ECUs that support no
    /// monitor (a transmission reporting only its comprehensive component monitor still counts) are kept.
    /// </summary>
    public static ReadinessReport? BuildReport(IEnumerable<(string Ecu, byte[] Payload)> replies, bool isSimulated)
    {
        var decoded = replies
            .Select(r => Decode(r.Payload, r.Ecu))
            .Where(r => r is not null)
            .Select(r => r!)
            .ToList();
        if (decoded.Count == 0)
            return null;

        return new ReadinessReport
        {
            ReadAt = Clock.UtcNow,
            Monitors = decoded.SelectMany(r => r.Monitors).ToList(),
            MilOn = decoded.Any(r => r.MilOn),
            DtcCount = decoded.Sum(r => r.DtcCount),
            IsSimulated = isSimulated,
        };
    }
}
