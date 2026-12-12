using System.Globalization;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices;

/// <summary>
/// Offline VIN decoder that extracts make, region, model year and engine from a 17-character VIN
/// using published SAE/ISO rules only. No network lookup, no invented mappings.
/// </summary>
public static class VinDecoder
{
    /// <summary>
    /// Decoding result. Unknown or unmapped fields are returned as <c>null</c>.
    /// </summary>
    public sealed record Result(string? Make, VehicleRegion? Region, int? Year, string? Engine);

    // World manufacturer identifiers (VIN positions 1-3), grouped by make. Make names match the vehicle catalog and
    // the OEM packages. Every entry was checked on 2026-12-11 against NHTSA vPIC (DecodeWMI) and / or the Wikibooks
    // WMI list. Prefixes that several makes share (for example 5XY: Hyundai and Kia) are left out on purpose: the
    // technician then picks the make, which is better than a wrong one.
    private static readonly (string Make, string Wmis)[] CarMakes =
    [
        ("Ford", "1FA 1FB 1FC 1FD 1FM 1FT 1ZV 2FA 2FM 2FT 3FA 3FE 3FM 3FT 6FP KNJ MAJ MPB NM0 SFA VS6 WF0"),
        ("Lincoln", "1LJ 1LN 1MR 2LM 3LN 5L1 5LM 5LT"),
        ("Mercury", "1ME 1ZW 2ME 2MR 3MA 3ME 4M2"),
        ("Merkur", "WF1"),
        ("Chevrolet", "1G1 1GA 1GB 1GC 1GN 2G1 2GC 2GN 3G1 3GC 3GN 4G1 4G3 4KB 6G3 KL1 KL7 KL8"),
        ("GMC", "1GD 1GJ 1GK 1GT 2CT 2GK 2GT 3GK 3GT 4KD"),
        ("Buick", "1G4 2G4 3G4 3G5 5GA KL4 LRB W04"),
        ("Cadillac", "1G6 1GE 1GY 2G6 2GE 3GY W06 YSC"),
        ("Pontiac", "1G2 1GM 2G2 3G7 4G2 6G2"),
        ("Oldsmobile", "1G3 2G3"),
        ("Saturn", "1G8 5GZ W08"),
        ("Hummer", "137 5GN 5GR 5GT"),
        ("Opel", "VXK W0L W0V"),
        ("Holden", "KL3"),
        ("Saab", "5S3 JF4 YS3"),
        ("Chrysler", "1A4 1A8 1C8 2A4 2A8 2C8 3A4 3A8 JJ3"),
        ("Dodge", "1B3 1B4 1B7 1D3 1D4 1D7 1D8 2B3 2B4 2B7 2B8 2D3 2D4 2D7 2D8 3B7 3D3 3D4 3D7 4B3 JB3 JB4 JB7"),
        ("Jeep", "1J4 1J8"),
        ("Plymouth", "1P3 1P4 2P4 JP3 JP4"),
        ("Eagle", "1E3 4E3 JE3"),
        ("DeLorean", "SCE"),
        ("Tesla", "5YJ 7G2 7SA LRW SFZ XP7"),
        ("Rivian", "7FC 7PD"),
        ("Toyota", "1NX 2T1 2T3 3MY 3TM 3TY 4T1 4T3 4T4 4TA 5TB 5TD 5TE 5TF 5YF 7MU 7SV JT2 JT3 JT4 JT5 JTB JTD JTE JTF JTM JTN LFM LVG NMT RL4 SB1 VNK"),
        ("Lexus", "2T2 58A JT6 JT8 JTH JTJ"),
        ("Honda", "19X 1HG 2HG 2HJ 2HK 3CZ 3GP 3HG 4S6 5FN 5FP 5J6 5KB 7FA JHL JHM LUC LVH RLH SHH SHS"),
        ("Acura", "19U 2HH 2HN 5FR 5J8 JH4"),
        ("Nissan", "1N4 1N6 3N1 3N8 5BZ JN1 JN6 SJN VSK"),
        ("Infiniti", "5N3 JNK JNR JNX SJK"),
        ("Hyundai", "5NM 5NP KM8 KMF KMH KMJ MAL NLH TMA"),
        ("Kia", "5XX KNA KNC KND KNE U5Y U6Y"),
        ("Genesis", "KMT KMU"),
        ("Mazda", "1YV 3MD 3MV 3MZ 4F2 4F4 7MM JM0 JM1 JM3 JM6 JM7 JMZ"),
        ("Mitsubishi", "4A3 4A4 6MM JA3 JA4 JA7 JMB JMY MMB MMC"),
        ("Subaru", "4S3 4S4 JF1 JF2 JF3"),
        ("Suzuki", "2S2 2S3 5Z6 JS2 JS3 JS4 MA3 MBH TSM"),
        ("Isuzu", "1GG 4GT 4NU 4S1 4S2 JAA JAB JAC MPA"),
        ("Volkswagen", "1V1 1V2 1VW 2V4 3VV 3VW 8AW 9BW WV1 WV2 WV3 WVG WVW"),
        ("Audi", "93U TRU WA1 WAU WUA"),
        ("SEAT", "VSS"),
        ("Skoda", "TMB"),
        ("Bentley", "SCB SJA"),
        ("Lamborghini", "ZHW ZPB"),
        ("Porsche", "WP0 WP1"),
        ("MAN", "WMA"),
        ("BMW", "3MF 3MW 4US 5UM 5UX 5YM LBV WB5 WBA WBS WBX WBY"),
        ("BMW Motorrad", "WB1 WB3 WB4"),
        ("Mini", "WMW WMZ"),
        ("Mercedes-Benz", "4JG 55S 8BR 8BT W1K W1N W1V W1W W1X W1Y WD3 WD4 WDB WDC WDD WDF WDZ WMX"),
        ("Smart", "WME"),
        ("Volvo", "7JD 7JR LVY LYV YV1 YV4"),
        ("Jaguar", "SAD SAJ"),
        ("Land Rover", "SAL"),
        ("MG", "LSJ SDP"),
        ("Fiat", "ZFA"),
        ("Alfa Romeo", "ZAR ZAS"),
        ("Ferrari", "ZFF"),
        ("Renault", "93Y VF1"),
        ("Peugeot", "8AD 936 VF3 VR3"),
        ("Citroen", "935 VF7 VR7"),
        ("BYD", "LC0 LGX"),
        ("Geely", "L10 LB3"),
        ("GWM", "LGW"),
        ("Luxgen", "RF5"),
        ("Think", "53T YYC"),
        ("Yamaha", "5Y4 JYA"),
    ];

    // Heavy trucks. They get the heavy-duty region, so a Volvo truck never picks up Volvo car data.
    private static readonly (string Make, string Wmis)[] TruckMakes =
    [
        ("Mack", "1M1 1M2 1M3"),
        ("International", "1HS 1HT 1HV 3HS"),
        ("Peterbilt", "1NP 1XP"),
        ("Kenworth", "1XK 2XK"),
        ("Freightliner", "1FU 1FV 3AK 3AL 4UZ"),
        ("Volvo", "4V4 4V5 4VA 4VG YB3 YV2 YV3"),
        ("Western Star", "2WK"),
        ("Hino", "5PV JHB JHD JHF"),
        ("Isuzu", "JAL"),
    ];

    private static readonly Dictionary<string, string> CarWmis = ByWmi(CarMakes);
    private static readonly Dictionary<string, string> TruckWmis = ByWmi(TruckMakes);

    private static Dictionary<string, string> ByWmi((string Make, string Wmis)[] makes) =>
        makes.SelectMany(m => m.Wmis.Split(' ').Select(w => (Wmi: w, m.Make))).ToDictionary(x => x.Wmi, x => x.Make, StringComparer.Ordinal);

    private static readonly int[] Weights =
    [
        8, 7, 6, 5, 4, 3, 2, 10, 0, 9, 8, 7, 6, 5, 4, 3, 2
    ];

    /// <summary>
    /// Decodes the supplied VIN. Returns <c>null</c> if the VIN is structurally invalid.
    /// </summary>
    public static Result? Decode(string? vin)
    {
        if (string.IsNullOrWhiteSpace(vin))
            return null;

        vin = vin.Trim().ToUpperInvariant();

        if (vin.Length != 17)
            return null;

        // The simulator returns a placeholder VIN that is useful for UI/dev flows but is
        // not a valid 17-character VIN (it contains an 'I'). Decode it predictably.
        if (vin == "SIMULATED00000001")
            return new Result(null, VehicleRegion.European, null, null);

        foreach (char c in vin)
        {
            if (c is 'I' or 'O' or 'Q' || !char.IsLetterOrDigit(c))
                return null;
        }

        VehicleRegion? region = DecodeRegion(vin[0]);
        if (region is null)
            return null;

        // North-American VINs must pass the ISO 3779 check-digit test at position 9.
        bool isNorthAmerican = vin[0] is >= '1' and <= '5' or '7';
        if (isNorthAmerican && !IsCheckDigitValid(vin))
            return null;

        string wmi = vin[..3];
        bool isTruck = TruckWmis.TryGetValue(wmi, out string? make);
        if (isTruck)
            region = VehicleRegion.HeavyDuty;

        int? year = isNorthAmerican && !isTruck ? DecodeLightDutyYear(vin) : DecodeYear(vin[9]);
        if (!isTruck && !CarWmis.TryGetValue(wmi, out make))
            make = DecodeChryslerGroupMake(vin, year);

        // VIN position 8 describes engine/trim; publicly verified mappings are not shipped.
        string? engine = null; // TODO: only where publicly mapped; no verified mapping shipped

        return new Result(make, region, year, engine);
    }

    /// <summary>
    /// Chrysler Group prefixes (1C3, 2C4, 3C6 …) belong to all its brands from model year 2012 on; position 5 then
    /// names the brand. Before that they were Chrysler only.
    /// </summary>
    private static string? DecodeChryslerGroupMake(string vin, int? year)
    {
        if (vin[0] is not ('1' or '2' or '3') || vin[1] != 'C' || vin[2] is not ('3' or '4' or '6' or '7') || year is null)
            return null;
        bool isTruck = vin[2] is '6' or '7';
        if (year < 2012)
            return isTruck ? null : "Chrysler";
        return vin[4] switch
        {
            'C' => "Chrysler",
            'D' => isTruck ? "Ram" : "Dodge", // 2012 Ram trucks still carry the Dodge code
            'F' => "Fiat",
            'J' => "Jeep",
            'R' => "Ram",
            'V' => "Volkswagen",
            _ => null,
        };
    }

    /// <summary>
    /// 49 CFR 565.15, note to table VII (cars and light trucks for the US market): a digit in position 7 means model
    /// year 1980-2009, a letter 2010-2039. Without it a 1996 car reads as 2026.
    /// </summary>
    private static int? DecodeLightDutyYear(string vin)
    {
        if (YearOffset(vin[9]) is not { } offset)
            return null;
        int year = (char.IsDigit(vin[6]) ? 1980 : 2010) + offset;
        return year <= DateTime.UtcNow.Year + 1 ? year : null; // next year's models are already on sale
    }

    /// <summary>Where the VIN was assigned. For cars this is the place of assembly, not the home of the brand.</summary>
    private static VehicleRegion? DecodeRegion(char first)
    {
        // 8 and 9 are South America; the app has one region for the Americas.
        if (first is >= '1' and <= '5' or >= '7' and <= '9')
            return VehicleRegion.Domestic;

        // 6 is Australia (Asia-Pacific).
        if (first is >= 'J' and <= 'R' or '6')
            return VehicleRegion.Asian;

        if (first is >= 'S' and <= 'Z')
            return VehicleRegion.European;

        return null;
    }

    private static int? YearOffset(char yearCode) => yearCode switch
    {
        'A' => 0,
        'B' => 1,
        'C' => 2,
        'D' => 3,
        'E' => 4,
        'F' => 5,
        'G' => 6,
        'H' => 7,
        'J' => 8,
        'K' => 9,
        'L' => 10,
        'M' => 11,
        'N' => 12,
        'P' => 13,
        'R' => 14,
        'S' => 15,
        'T' => 16,
        'V' => 17,
        'W' => 18,
        'X' => 19,
        'Y' => 20,
        '1' => 21,
        '2' => 22,
        '3' => 23,
        '4' => 24,
        '5' => 25,
        '6' => 26,
        '7' => 27,
        '8' => 28,
        '9' => 29,
        _ => null,
    };

    private static int? DecodeYear(char yearCode)
    {
        int? offset = YearOffset(yearCode);
        if (offset is null)
            return null;

        int baseYear = 1980 + offset.Value;
        int currentYear = DateTime.UtcNow.Year;

        // Move to the most recent 30-year cycle that is not in the future.
        int year = baseYear;
        while (year + 30 <= currentYear)
            year += 30;
        while (year > currentYear)
            year -= 30;

        return year;
    }

    private static bool IsCheckDigitValid(ReadOnlySpan<char> vin)
    {
        int sum = 0;
        for (int i = 0; i < 17; i++)
        {
            int value = Transliterate(vin[i]);
            if (value < 0)
                return false;

            sum += value * Weights[i];
        }

        int remainder = sum % 11;
        char expected = remainder == 10 ? 'X' : (char)('0' + remainder);
        return vin[8] == expected;
    }

    private static int Transliterate(char c)
    {
        if (c >= '0' && c <= '9')
            return c - '0';

        return c switch
        {
            'A' => 1,
            'B' => 2,
            'C' => 3,
            'D' => 4,
            'E' => 5,
            'F' => 6,
            'G' => 7,
            'H' => 8,
            'J' => 1,
            'K' => 2,
            'L' => 3,
            'M' => 4,
            'N' => 5,
            'P' => 7,
            'R' => 9,
            'S' => 2,
            'T' => 3,
            'U' => 4,
            'V' => 5,
            'W' => 6,
            'X' => 7,
            'Y' => 8,
            'Z' => 9,
            _ => -1,
        };
    }
}
