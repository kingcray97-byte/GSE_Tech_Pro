using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Protocols.Obd2;

/// <summary>
/// OBD-II service $06, on-board monitoring test results, per <b>SAE J1979 / ISO 15031-5</b>.
/// <list type="bullet">
///   <item>Support: <c>06 00</c> → <c>46 00 A B C D</c>, bit 7 of A = ID $01 ... bit 0 of D = ID $20
///   ("IDs $21–$40 supported", asked with <c>06 20</c>, and so on up to $E0).</item>
///   <item>CAN (ISO 15765-4): <c>06 MID</c> → <c>46</c> followed by 9-byte records
///   <c>MID TID UASID TVhi TVlo MINhi MINlo MAXhi MAXlo</c>. The unit and scaling ID (UASID,
///   SAE J1979-DA) says how to convert the three values; $81 and up are signed.</item>
///   <item>Legacy (J1850, ISO 9141-2, ISO 14230-4): <c>06 TID</c> → <c>46 TID CID TVhi TVlo TLhi TLlo</c>,
///   one message per component. CID bit 7 set = the limit is a minimum, clear = a maximum.
///   Legacy values carry no standard scaling, so they are shown raw.</item>
/// </list>
/// Pass/fail uses only the limits the ECU reports.
/// </summary>
public static class Obd2MonitorTests
{
    public const byte Service = 0x06;
    public const byte PositiveResponse = 0x46;
    private const int CanRecordLength = 9;

    /// <summary>One J1979-DA unit and scaling ID: value = raw (two's complement when signed) × Scale + Offset.</summary>
    public sealed record UnitScaling(bool Signed, double Scale, double Offset, string Unit);

    /// <summary>
    /// SAE J1979-DA unit and scaling IDs (cross-checked against the python-OBD UAS_IDS table).
    /// $2E (true/false) and any ID not listed here are shown raw.
    /// </summary>
    public static readonly IReadOnlyDictionary<byte, UnitScaling> UnitScalings = new Dictionary<byte, UnitScaling>
    {
        [0x01] = new(false, 1, 0, ""),
        [0x02] = new(false, 0.1, 0, ""),
        [0x03] = new(false, 0.01, 0, ""),
        [0x04] = new(false, 0.001, 0, ""),
        [0x05] = new(false, 0.0000305, 0, ""),
        [0x06] = new(false, 0.000305, 0, ""),
        [0x07] = new(false, 0.25, 0, "rpm"),
        [0x08] = new(false, 0.01, 0, "km/h"),
        [0x09] = new(false, 1, 0, "km/h"),
        [0x0A] = new(false, 0.122, 0, "mV"),
        [0x0B] = new(false, 0.001, 0, "V"),
        [0x0C] = new(false, 0.01, 0, "V"),
        [0x0D] = new(false, 0.00390625, 0, "mA"),
        [0x0E] = new(false, 0.001, 0, "A"),
        [0x0F] = new(false, 0.01, 0, "A"),
        [0x10] = new(false, 1, 0, "ms"),
        [0x11] = new(false, 100, 0, "ms"),
        [0x12] = new(false, 1, 0, "s"),
        [0x13] = new(false, 1, 0, "mΩ"),
        [0x14] = new(false, 1, 0, "Ω"),
        [0x15] = new(false, 1, 0, "kΩ"),
        [0x16] = new(false, 0.1, -40.0, "°C"),
        [0x17] = new(false, 0.01, 0, "kPa"),
        [0x18] = new(false, 0.0117, 0, "kPa"),
        [0x19] = new(false, 0.079, 0, "kPa"),
        [0x1A] = new(false, 1, 0, "kPa"),
        [0x1B] = new(false, 10, 0, "kPa"),
        [0x1C] = new(false, 0.01, 0, "°"),
        [0x1D] = new(false, 0.5, 0, "°"),
        [0x1E] = new(false, 0.0000305, 0, "ratio"),
        [0x1F] = new(false, 0.05, 0, "ratio"),
        [0x20] = new(false, 0.00390625, 0, "ratio"),
        [0x21] = new(false, 1, 0, "mHz"),
        [0x22] = new(false, 1, 0, "Hz"),
        [0x23] = new(false, 1, 0, "kHz"),
        [0x24] = new(false, 1, 0, "counts"),
        [0x25] = new(false, 1, 0, "km"),
        [0x26] = new(false, 0.1, 0, "mV/ms"),
        [0x27] = new(false, 0.01, 0, "g/s"),
        [0x28] = new(false, 1, 0, "g/s"),
        [0x29] = new(false, 0.25, 0, "Pa/s"),
        [0x2A] = new(false, 0.001, 0, "kg/h"),
        [0x2B] = new(false, 1, 0, "switches"),
        [0x2C] = new(false, 0.01, 0, "g/cyl"),
        [0x2D] = new(false, 0.01, 0, "mg/stroke"),
        [0x2F] = new(false, 0.01, 0, "%"),
        [0x30] = new(false, 0.001526, 0, "%"),
        [0x31] = new(false, 0.001, 0, "L"),
        [0x32] = new(false, 0.0000305, 0, "in"),
        [0x33] = new(false, 0.00024414, 0, "ratio"),
        [0x34] = new(false, 1, 0, "min"),
        [0x35] = new(false, 10, 0, "ms"),
        [0x36] = new(false, 0.01, 0, "g"),
        [0x37] = new(false, 0.1, 0, "g"),
        [0x38] = new(false, 1, 0, "g"),
        [0x39] = new(false, 0.01, -327.68, "%"),
        [0x3A] = new(false, 0.001, 0, "g"),
        [0x3B] = new(false, 0.0001, 0, "g"),
        [0x3C] = new(false, 0.1, 0, "µs"),
        [0x3D] = new(false, 0.01, 0, "mA"),
        [0x3E] = new(false, 0.00006103516, 0, "mm²"),
        [0x3F] = new(false, 0.01, 0, "L"),
        [0x40] = new(false, 1, 0, "ppm"),
        [0x41] = new(false, 0.01, 0, "µA"),
        [0x81] = new(true, 1, 0, ""),
        [0x82] = new(true, 0.1, 0, ""),
        [0x83] = new(true, 0.01, 0, ""),
        [0x84] = new(true, 0.001, 0, ""),
        [0x85] = new(true, 0.0000305, 0, ""),
        [0x86] = new(true, 0.000305, 0, ""),
        [0x87] = new(true, 1, 0, "ppm"),
        [0x8A] = new(true, 0.122, 0, "mV"),
        [0x8B] = new(true, 0.001, 0, "V"),
        [0x8C] = new(true, 0.01, 0, "V"),
        [0x8D] = new(true, 0.00390625, 0, "mA"),
        [0x8E] = new(true, 0.001, 0, "A"),
        [0x90] = new(true, 1, 0, "ms"),
        [0x96] = new(true, 0.1, 0, "°C"),
        [0x99] = new(true, 0.1, 0, "kPa"),
        [0x9C] = new(true, 0.01, 0, "°"),
        [0x9D] = new(true, 0.5, 0, "°"),
        [0xA8] = new(true, 1, 0, "g/s"),
        [0xA9] = new(true, 0.25, 0, "Pa/s"),
        [0xAD] = new(true, 0.01, 0, "mg/stroke"),
        [0xAE] = new(true, 0.1, 0, "mg/stroke"),
        [0xAF] = new(true, 0.01, 0, "%"),
        [0xB0] = new(true, 0.003052, 0, "%"),
        [0xB1] = new(true, 2, 0, "mV/s"),
        [0xFC] = new(true, 0.01, 0, "kPa"),
        [0xFD] = new(true, 0.001, 0, "kPa"),
        [0xFE] = new(true, 0.25, 0, "Pa"),
    };

    /// <summary>Standardized test IDs $01–$0C (SAE J1979); $80 and up are manufacturer defined.</summary>
    public static string TestName(byte testId) => testId switch
    {
        0x01 => "Rich to lean sensor threshold voltage",
        0x02 => "Lean to rich sensor threshold voltage",
        0x03 => "Low sensor voltage for switch time calculation",
        0x04 => "High sensor voltage for switch time calculation",
        0x05 => "Rich to lean sensor switch time",
        0x06 => "Lean to rich sensor switch time",
        0x07 => "Minimum sensor voltage for test cycle",
        0x08 => "Maximum sensor voltage for test cycle",
        0x09 => "Time between sensor transitions",
        0x0A => "Sensor period",
        0x0B => "Misfire counts, average of last ten driving cycles",
        0x0C => "Misfire counts, last/current driving cycle",
        >= 0x80 => $"Manufacturer test ${testId:X2}",
        _ => $"Test ${testId:X2}",
    };

    /// <summary>Monitor names for the standard CAN OBD monitor IDs (SAE J1979-DA); others are manufacturer specific.</summary>
    public static string MonitorName(byte mid) => mid switch
    {
        >= 0x01 and <= 0x10 => $"O2 Sensor Bank {(mid - 1) / 4 + 1} Sensor {(mid - 1) % 4 + 1}",
        >= 0x21 and <= 0x24 => $"Catalyst Bank {mid - 0x20}",
        >= 0x31 and <= 0x34 => $"EGR Monitor Bank {mid - 0x30}",
        >= 0x35 and <= 0x38 => $"VVT Monitor Bank {mid - 0x34}",
        0x39 => "EVAP Monitor (Cap Off / 0.150\")",
        0x3A => "EVAP Monitor (0.090\")",
        0x3B => "EVAP Monitor (0.040\")",
        0x3C => "EVAP Monitor (0.020\")",
        0x3D => "Purge Flow Monitor",
        >= 0x41 and <= 0x50 => $"O2 Sensor Heater Bank {(mid - 0x41) / 4 + 1} Sensor {(mid - 0x41) % 4 + 1}",
        >= 0x61 and <= 0x64 => $"Heated Catalyst Bank {mid - 0x60}",
        >= 0x71 and <= 0x74 => $"Secondary Air Monitor {mid - 0x70}",
        >= 0x81 and <= 0x84 => $"Fuel System Monitor Bank {mid - 0x80}",
        >= 0x85 and <= 0x88 => $"Boost Pressure Control Bank {mid - 0x84}",
        0x90 or 0x91 => $"NOx Adsorber Bank {mid - 0x8F}",
        0x98 or 0x99 => $"NOx Catalyst Bank {mid - 0x97}",
        0xA1 => "Misfire Monitor General Data",
        >= 0xA2 and <= 0xAD => $"Misfire Cylinder {mid - 0xA1}",
        0xB0 or 0xB1 => $"PM Filter Bank {mid - 0xAF}",
        _ => $"Manufacturer specific (MID ${mid:X2})",
    };

    public static byte[] BuildRequest(byte id) => new[] { Service, id };

    /// <summary>
    /// Decodes a support reply for <paramref name="rangeId"/> ($00, $20 … $E0) into the IDs it marks
    /// supported, the next range flag included. The bitmap is the last four bytes, which covers both
    /// <c>46 00 A B C D</c> and legacy replies that put a component byte before it.
    /// </summary>
    public static IReadOnlyList<byte>? DecodeSupport(ReadOnlySpan<byte> payload, byte rangeId)
    {
        if (payload.Length < 6 || payload[0] != PositiveResponse || payload[1] != rangeId)
            return null;
        var bitmap = payload[^4..];
        var ids = new List<byte>();
        for (var i = 0; i < 32; i++)
        {
            if ((bitmap[i / 8] & (0x80 >> (i % 8))) != 0)
                ids.Add((byte)(rangeId + i + 1));
        }
        return ids;
    }

    /// <summary>Decodes a CAN reply <c>46 {MID TID UASID TV MIN MAX}…</c>; malformed tails are ignored.</summary>
    public static IReadOnlyList<MonitorTestResult> DecodeCan(string ecu, ReadOnlySpan<byte> payload)
    {
        var results = new List<MonitorTestResult>();
        if (payload.Length < 1 + CanRecordLength || payload[0] != PositiveResponse)
            return results;

        for (var at = 1; at + CanRecordLength <= payload.Length; at += CanRecordLength)
        {
            var r = payload.Slice(at, CanRecordLength);
            var mid = r[0];
            if (mid % 0x20 == 0)
                continue; // a support bitmap, not a test record
            var tid = r[1];
            var uasid = r[2];
            ushort rawValue = (ushort)(r[3] << 8 | r[4]);
            ushort rawMin = (ushort)(r[5] << 8 | r[6]);
            ushort rawMax = (ushort)(r[7] << 8 | r[8]);

            var hasScaling = UnitScalings.TryGetValue(uasid, out var scaling);
            var signed = hasScaling ? scaling!.Signed : uasid >= 0x81;
            double Raw(ushort v) => signed ? (short)v : v;
            double Convert(ushort v) => hasScaling ? Raw(v) * scaling!.Scale + scaling.Offset : Raw(v);

            results.Add(new MonitorTestResult
            {
                Ecu = ecu,
                MonitorId = mid,
                MonitorName = MonitorName(mid),
                TestId = tid,
                TestName = TestName(tid),
                Value = Convert(rawValue),
                Min = Convert(rawMin),
                Max = Convert(rawMax),
                Unit = hasScaling ? scaling!.Unit : "",
                IsScaled = hasScaling,
                UnitAndScalingId = uasid,
                Passed = Raw(rawMin) <= Raw(rawValue) && Raw(rawValue) <= Raw(rawMax),
            });
        }

        return results;
    }

    /// <summary>Decodes a legacy reply <c>46 TID CID TV TL</c> (raw values, one limit), or null when not one.</summary>
    public static MonitorTestResult? DecodeLegacy(string ecu, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 7 || payload[0] != PositiveResponse || payload[1] % 0x20 == 0)
            return null;

        var tid = payload[1];
        var cid = payload[2];
        var isMinimum = (cid & 0x80) != 0;
        double value = payload[3] << 8 | payload[4];
        double limit = payload[5] << 8 | payload[6];

        return new MonitorTestResult
        {
            Ecu = ecu,
            MonitorName = tid >= 0x80 ? "Manufacturer specific" : "Standard test",
            TestId = tid,
            ComponentId = (byte)(cid & 0x7F),
            TestName = TestName(tid),
            Value = value,
            Min = isMinimum ? limit : null,
            Max = isMinimum ? null : limit,
            Passed = isMinimum ? value >= limit : value <= limit,
        };
    }

    /// <summary>
    /// The full service $06 read: ask which IDs are supported ($00, then $20 … $E0 while the next
    /// range is flagged), then ask each supported ID and decode every reply. <paramref name="request"/>
    /// sends one J1979 request and returns every ECU's reply.
    /// </summary>
    public static async Task<MonitorTestReport> ReadAsync(
        Func<byte[], CancellationToken, Task<IReadOnlyList<(string Ecu, byte[] Payload)>>> request,
        bool isCan,
        bool isSimulated,
        CancellationToken cancellationToken)
    {
        var supported = new SortedSet<byte>();
        for (var range = 0; range <= 0xE0; range += 0x20)
        {
            var more = false;
            foreach (var (_, payload) in await request(BuildRequest((byte)range), cancellationToken).ConfigureAwait(false))
            {
                if (DecodeSupport(payload, (byte)range) is not { } ids)
                    continue;
                foreach (var id in ids)
                {
                    if (id % 0x20 != 0)
                        supported.Add(id);
                    else if (id == range + 0x20)
                        more = true;
                }
            }
            if (!more)
                break;
        }

        var results = new List<MonitorTestResult>();
        foreach (var id in supported)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (ecu, payload) in await request(BuildRequest(id), cancellationToken).ConfigureAwait(false))
            {
                if (isCan)
                    results.AddRange(DecodeCan(ecu, payload));
                else if (DecodeLegacy(ecu, payload) is { } legacy)
                    results.Add(legacy);
            }
        }

        return new MonitorTestReport { Results = results, IsCan = isCan, IsSimulated = isSimulated };
    }
}
