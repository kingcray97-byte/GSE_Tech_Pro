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

    /// <summary>
    /// One unit and scaling ID: value = raw (two's complement when signed) × Scale + Offset.
    /// <see cref="Source"/> cites where the scaling comes from.
    /// </summary>
    public sealed record UnitScaling(bool Signed, double Scale, double Offset, string Unit, string Source);

    /// <summary>
    /// Source for unit and scaling IDs that ISO 15031-5:2006 / SAE J1979 (2006) do not define. They were added in a
    /// later SAE J1979-DA revision, which we do not have; these values follow the open-source python-OBD table.
    /// TODO: needs spec from manual: confirm against SAE J1979-DA.
    /// </summary>
    public const string PythonObd =
        "python-OBD obd/UnitsAndScaling.py UAS_IDS (https://github.com/brendan-w/python-OBD); not in ISO 15031-5:2006, TODO: confirm in SAE J1979-DA";

    /// <summary>
    /// Unit and scaling IDs for CAN service $06. $01–$7F are unsigned, $80–$FE signed, $00 and $FF reserved
    /// (ISO 15031-5:2006 Annex E, p.154). Every entry cites its table. $2E (true/false, $0000 = false,
    /// $0001 = true: Annex E Table E.46, p.166) is not a scaled number and is shown raw, as is any ID not listed here.
    /// SAE J1979 (2006 ballot) Annex E lists the same IDs as ISO 15031-5:2006.
    /// </summary>
    public static readonly IReadOnlyDictionary<byte, UnitScaling> UnitScalings = new Dictionary<byte, UnitScaling>
    {
        [0x01] = new(false, 1, 0, "", "ISO 15031-5:2006 Annex E Table E.1, p.154"),
        [0x02] = new(false, 0.1, 0, "", "ISO 15031-5:2006 Annex E Table E.2, p.154"),
        [0x03] = new(false, 0.01, 0, "", "ISO 15031-5:2006 Annex E Table E.3, p.154"),
        [0x04] = new(false, 0.001, 0, "", "ISO 15031-5:2006 Annex E Table E.4, p.155"),
        [0x05] = new(false, 0.0000305, 0, "", "ISO 15031-5:2006 Annex E Table E.5, p.155"),
        [0x06] = new(false, 0.000305, 0, "", "ISO 15031-5:2006 Annex E Table E.6, p.155"),
        [0x07] = new(false, 0.25, 0, "rpm", "ISO 15031-5:2006 Annex E Table E.7, p.155"),
        [0x08] = new(false, 0.01, 0, "km/h", "ISO 15031-5:2006 Annex E Table E.8, p.156"),
        [0x09] = new(false, 1, 0, "km/h", "ISO 15031-5:2006 Annex E Table E.9, p.156"),
        [0x0A] = new(false, 0.122, 0, "mV", "ISO 15031-5:2006 Annex E Table E.10, p.156"),
        [0x0B] = new(false, 0.001, 0, "V", "ISO 15031-5:2006 Annex E Table E.11, p.156"),
        [0x0C] = new(false, 0.01, 0, "V", "ISO 15031-5:2006 Annex E Table E.12, p.157"),
        [0x0D] = new(false, 0.00390625, 0, "mA", "ISO 15031-5:2006 Annex E Table E.13, p.157"),
        [0x0E] = new(false, 0.001, 0, "A", "ISO 15031-5:2006 Annex E Table E.14, p.157"),
        [0x0F] = new(false, 0.01, 0, "A", "ISO 15031-5:2006 Annex E Table E.15, p.157"),
        [0x10] = new(false, 1, 0, "ms", "ISO 15031-5:2006 Annex E Table E.16, p.158"),
        [0x11] = new(false, 100, 0, "ms", "ISO 15031-5:2006 Annex E Table E.17, p.158"),
        [0x12] = new(false, 1, 0, "s", "ISO 15031-5:2006 Annex E Table E.18, p.158"),
        [0x13] = new(false, 1, 0, "mΩ", "ISO 15031-5:2006 Annex E Table E.19, p.158"),
        [0x14] = new(false, 1, 0, "Ω", "ISO 15031-5:2006 Annex E Table E.20, p.159"),
        [0x15] = new(false, 1, 0, "kΩ", "ISO 15031-5:2006 Annex E Table E.21, p.159"),
        [0x16] = new(false, 0.1, -40.0, "°C", "ISO 15031-5:2006 Annex E Table E.22, p.159"),
        [0x17] = new(false, 0.01, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.23, p.160"),
        [0x18] = new(false, 0.0117, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.24, p.160"),
        [0x19] = new(false, 0.079, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.25, p.160"),
        [0x1A] = new(false, 1, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.26, p.161"),
        [0x1B] = new(false, 10, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.27, p.161"),
        [0x1C] = new(false, 0.01, 0, "°", "ISO 15031-5:2006 Annex E Table E.28, p.161"),
        [0x1D] = new(false, 0.5, 0, "°", "ISO 15031-5:2006 Annex E Table E.29, p.162"),
        [0x1E] = new(false, 0.0000305, 0, "ratio", "ISO 15031-5:2006 Annex E Table E.30, p.162"),
        [0x1F] = new(false, 0.05, 0, "ratio", "ISO 15031-5:2006 Annex E Table E.31, p.162"),
        [0x20] = new(false, 0.00390625, 0, "ratio", "ISO 15031-5:2006 Annex E Table E.32, p.163"),
        [0x21] = new(false, 1, 0, "mHz", "ISO 15031-5:2006 Annex E Table E.33, p.163"),
        [0x22] = new(false, 1, 0, "Hz", "ISO 15031-5:2006 Annex E Table E.34, p.163"),
        [0x23] = new(false, 1, 0, "kHz", "ISO 15031-5:2006 Annex E Table E.35, p.163"),
        [0x24] = new(false, 1, 0, "counts", "ISO 15031-5:2006 Annex E Table E.36, p.164"),
        [0x25] = new(false, 1, 0, "km", "ISO 15031-5:2006 Annex E Table E.37, p.164"),
        [0x26] = new(false, 0.1, 0, "mV/ms", "ISO 15031-5:2006 Annex E Table E.38, p.164"),
        [0x27] = new(false, 0.01, 0, "g/s", "ISO 15031-5:2006 Annex E Table E.39, p.164"),
        [0x28] = new(false, 1, 0, "g/s", "ISO 15031-5:2006 Annex E Table E.40, p.165"),
        [0x29] = new(false, 0.25, 0, "Pa/s", "ISO 15031-5:2006 Annex E Table E.41, p.165"),
        [0x2A] = new(false, 0.001, 0, "kg/h", "ISO 15031-5:2006 Annex E Table E.42, p.165"),
        [0x2B] = new(false, 1, 0, "switches", "ISO 15031-5:2006 Annex E Table E.43, p.165"),
        [0x2C] = new(false, 0.01, 0, "g/cyl", "ISO 15031-5:2006 Annex E Table E.44, p.166"),
        [0x2D] = new(false, 0.01, 0, "mg/stroke", "ISO 15031-5:2006 Annex E Table E.45, p.166"),
        [0x2F] = new(false, 0.01, 0, "%", "ISO 15031-5:2006 Annex E Table E.47, p.166"),
        [0x30] = new(false, 0.001526, 0, "%", "ISO 15031-5:2006 Annex E Table E.48, p.167"),
        [0x31] = new(false, 0.001, 0, "L", "ISO 15031-5:2006 Annex E Table E.49, p.167"),
        [0x32] = new(false, 0.0000305, 0, "in", "ISO 15031-5:2006 Annex E Table E.50, p.167"),
        [0x33] = new(false, 0.00024414, 0, "ratio", "ISO 15031-5:2006 Annex E Table E.51, p.167"),
        [0x34] = new(false, 1, 0, "min", "ISO 15031-5:2006 Annex E Table E.52, p.168"),
        [0x35] = new(false, 10, 0, "ms", "ISO 15031-5:2006 Annex E Table E.53, p.168"),
        [0x36] = new(false, 0.01, 0, "g", "ISO 15031-5:2006 Annex E Table E.54, p.168"),
        [0x37] = new(false, 0.1, 0, "g", "ISO 15031-5:2006 Annex E Table E.55, p.168"),
        [0x38] = new(false, 1, 0, "g", "ISO 15031-5:2006 Annex E Table E.56, p.169"),
        [0x39] = new(false, 0.01, -327.68, "%", "ISO 15031-5:2006 Annex E Table E.57, p.169"),
        [0x3A] = new(false, 0.001, 0, "g", PythonObd),
        [0x3B] = new(false, 0.0001, 0, "g", PythonObd),
        [0x3C] = new(false, 0.1, 0, "µs", PythonObd),
        [0x3D] = new(false, 0.01, 0, "mA", PythonObd),
        [0x3E] = new(false, 0.00006103516, 0, "mm²", PythonObd),
        [0x3F] = new(false, 0.01, 0, "L", PythonObd),
        [0x40] = new(false, 1, 0, "ppm", PythonObd),
        [0x41] = new(false, 0.01, 0, "µA", PythonObd),
        [0x81] = new(true, 1, 0, "", "ISO 15031-5:2006 Annex E Table E.58, p.169"),
        [0x82] = new(true, 0.1, 0, "", "ISO 15031-5:2006 Annex E Table E.59, p.170"),
        [0x83] = new(true, 0.01, 0, "", "ISO 15031-5:2006 Annex E Table E.60, p.170"),
        [0x84] = new(true, 0.001, 0, "", "ISO 15031-5:2006 Annex E Table E.61, p.170"),
        [0x85] = new(true, 0.0000305, 0, "", "ISO 15031-5:2006 Annex E Table E.62, p.171"),
        [0x86] = new(true, 0.000305, 0, "", "ISO 15031-5:2006 Annex E Table E.63, p.171"),
        [0x87] = new(true, 1, 0, "ppm", PythonObd),
        [0x8A] = new(true, 0.122, 0, "mV", "ISO 15031-5:2006 Annex E Table E.64, p.171"),
        [0x8B] = new(true, 0.001, 0, "V", "ISO 15031-5:2006 Annex E Table E.65, p.172"),
        [0x8C] = new(true, 0.01, 0, "V", "ISO 15031-5:2006 Annex E Table E.66, p.172"),
        [0x8D] = new(true, 0.00390625, 0, "mA", "ISO 15031-5:2006 Annex E Table E.67, p.172"),
        [0x8E] = new(true, 0.001, 0, "A", "ISO 15031-5:2006 Annex E Table E.68, p.173"),
        [0x90] = new(true, 1, 0, "ms", "ISO 15031-5:2006 Annex E Table E.69, p.173"),
        [0x96] = new(true, 0.1, 0, "°C", "ISO 15031-5:2006 Annex E Table E.70, p.173"),
        [0x99] = new(true, 0.1, 0, "kPa", PythonObd),
        [0x9C] = new(true, 0.01, 0, "°", "ISO 15031-5:2006 Annex E Table E.71, p.174"),
        [0x9D] = new(true, 0.5, 0, "°", "ISO 15031-5:2006 Annex E Table E.72, p.174"),
        [0xA8] = new(true, 1, 0, "g/s", "ISO 15031-5:2006 Annex E Table E.73, p.174"),
        [0xA9] = new(true, 0.25, 0, "Pa/s", "ISO 15031-5:2006 Annex E Table E.74, p.175"),
        [0xAD] = new(true, 0.01, 0, "mg/stroke", PythonObd),
        [0xAE] = new(true, 0.1, 0, "mg/stroke", PythonObd),
        [0xAF] = new(true, 0.01, 0, "%", "ISO 15031-5:2006 Annex E Table E.75, p.175"),
        [0xB0] = new(true, 0.003052, 0, "%", "ISO 15031-5:2006 Annex E Table E.76, p.175"),
        [0xB1] = new(true, 2, 0, "mV/s", "ISO 15031-5:2006 Annex E Table E.77, p.176"),
        [0xFC] = new(true, 0.01, 0, "kPa", PythonObd),
        [0xFD] = new(true, 0.001, 0, "kPa", "ISO 15031-5:2006 Annex E Table E.78, p.176"),
        [0xFE] = new(true, 0.25, 0, "Pa", "ISO 15031-5:2006 Annex E Table E.79, p.176"),
    };

    /// <summary>
    /// Test IDs for CAN service $06 (ISO 15031-5:2006 7.6.3.3, Table 161 p.93 and Table 162). $01–$0C are
    /// standardized, $0D–$7F reserved for future standardization, $80–$FE manufacturer defined, $00 and $FF
    /// ISO/SAE reserved. Legacy (non-CAN) service $06 is recommended, not required, to follow the same $01–$1F
    /// meanings (6.6.3.2 note, p.53).
    /// </summary>
    public static string TestName(byte testId) => testId switch
    {
        0x01 => "Rich to lean sensor threshold voltage (constant)",
        0x02 => "Lean to rich sensor threshold voltage (constant)",
        0x03 => "Low sensor voltage for switch time calculation (constant)",
        0x04 => "High sensor voltage for switch time calculation (constant)",
        0x05 => "Rich to lean sensor switch time (calculated)",
        0x06 => "Lean to rich sensor switch time (calculated)",
        0x07 => "Minimum sensor voltage for test cycle (calculated)",
        0x08 => "Maximum sensor voltage for test cycle (calculated)",
        0x09 => "Time between sensor transitions (calculated)",
        0x0A => "Sensor period (calculated)",
        0x0B => "Misfire counts, EWMA of last ten driving cycles",
        0x0C => "Misfire counts, last/current driving cycle",
        >= 0x80 and <= 0xFE => $"Manufacturer test ${testId:X2}",
        _ => $"Reserved test ${testId:X2}",
    };

    /// <summary>
    /// Monitor names for CAN OBD monitor IDs, per SAE J1979 (2006 ballot) Annex D Table D.1, pp.192–194
    /// (ISO 15031-5:2006 Table D.1, pp.149–151 has the same IDs except VVT, boost, NOx and PM filter, which are
    /// J1979 2006 additions). $E1–$FF are vehicle manufacturer defined. IDs the 2006 table marks ISO/SAE reserved
    /// may be defined by a later SAE J1979-DA: TODO: needs spec from manual.
    /// </summary>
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
        0x85 or 0x86 => $"Boost Pressure Control Bank {mid - 0x84}",
        0x90 or 0x91 => $"NOx Adsorber Bank {mid - 0x8F}",
        0x98 or 0x99 => $"NOx Catalyst Bank {mid - 0x97}",
        0xA1 => "Misfire Monitor General Data",
        >= 0xA2 and <= 0xAD => $"Misfire Cylinder {mid - 0xA1}",
        0xB0 or 0xB1 => $"PM Filter Bank {mid - 0xAF}",
        >= 0xE1 => $"Manufacturer specific (MID ${mid:X2})",
        _ => $"Monitor ${mid:X2} (reserved in SAE J1979 2006)",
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
