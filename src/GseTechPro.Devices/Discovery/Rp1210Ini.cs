namespace GseTechPro.Devices.Discovery;

/// <summary>
/// One RP1210 device (an adapter plus link, e.g. "USB-Link 2,USB") offered by an installed RP1210 API
/// implementation. <see cref="DeviceId"/> is the number passed to <c>RP1210_ClientConnect</c>.
/// </summary>
public readonly record struct Rp1210VendorDescriptor(
    string Id,
    string VendorName,
    string DeviceName,
    string DllPath,
    IReadOnlyList<string> Protocols,
    short DeviceId = 1);

/// <summary>
/// Pure parser for the RP1210 install files, per the published TMC RP1210 convention. This class is
/// hardware- and platform-free so it is unit-testable in the AnyCPU assembly; the file reads live in
/// the x86 host (<c>Rp1210Discovery</c>).
/// <code>
/// ; %WINDIR%/RP121032.ini (the master list of installed implementations)
/// [RP1210Support]
/// APIImplementations=NULN2R32,DGDPA5MA
///
/// ; %WINDIR%/NULN2R32.ini (one per implementation; its API DLL is NULN2R32.dll)
/// [VendorInformation]
/// Name=NEXIQ Technologies USB-Link 2
/// Devices=1,2
/// [DeviceInformation1]
/// DeviceID=1
/// DeviceDescription=USB-Link 2,USB
/// DeviceName=USBLINK
/// [ProtocolInformation1]
/// ProtocolString=J1939
/// Devices=1,2
/// </code>
/// </summary>
public static class Rp1210IniParser
{
    /// <summary>Reads the implementation names from the master <c>RP121032.ini</c> text.</summary>
    public static IReadOnlyList<string> ParseApiImplementations(string masterIniText)
    {
        ArgumentNullException.ThrowIfNull(masterIniText);

        var sections = ParseSections(masterIniText);
        if (!sections.TryGetValue("RP1210Support", out var support))
            return Array.Empty<string>();

        return FirstValue(support, "APIImplementations")
            .Split(',')
            .Select(static n => n.Trim())
            .Where(static n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Parses one implementation's own INI (e.g. <c>NULN2R32.ini</c>) into one descriptor per
    /// <c>[DeviceInformationN]</c> section. Each device gets the protocols whose
    /// <c>[ProtocolInformationN]</c> section lists its device id (or lists no devices).
    /// </summary>
    /// <param name="implementationName">The name from <c>APIImplementations</c>, e.g. <c>NULN2R32</c>.</param>
    /// <param name="vendorIniText">The text of <c>&lt;implementationName&gt;.ini</c>.</param>
    /// <param name="dllPath">The API DLL to load for this implementation.</param>
    public static IReadOnlyList<Rp1210VendorDescriptor> ParseVendorIni(
        string implementationName, string vendorIniText, string dllPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(implementationName);
        ArgumentNullException.ThrowIfNull(vendorIniText);

        var sections = ParseSections(vendorIniText);
        if (!sections.TryGetValue("VendorInformation", out var vendorInfo) || string.IsNullOrWhiteSpace(dllPath))
            return Array.Empty<Rp1210VendorDescriptor>();

        var vendorName = FirstValue(vendorInfo, "Name");
        if (string.IsNullOrWhiteSpace(vendorName))
            vendorName = implementationName;

        // (protocol string, device ids it applies to; an empty list means every device).
        var protocolSections = sections
            .Where(static s => s.Key.StartsWith("ProtocolInformation", StringComparison.OrdinalIgnoreCase))
            .Select(static s => (Protocol: FirstValue(s.Value, "ProtocolString"), Devices: ParseIdList(FirstValue(s.Value, "Devices"))))
            .Where(static p => !string.IsNullOrWhiteSpace(p.Protocol))
            .ToArray();

        var result = new List<Rp1210VendorDescriptor>();
        foreach (var (sectionName, pairs) in sections)
        {
            if (!sectionName.StartsWith("DeviceInformation", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!short.TryParse(FirstValue(pairs, "DeviceID"), out var deviceId))
                continue;
            if (result.Any(d => d.DeviceId == deviceId))
                continue;

            var description = FirstValue(pairs, "DeviceDescription", "DeviceName");
            if (string.IsNullOrWhiteSpace(description))
                description = $"Device {deviceId}";

            var protocols = protocolSections
                .Where(p => p.Devices.Count == 0 || p.Devices.Contains(deviceId))
                .Select(static p => p.Protocol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            result.Add(new Rp1210VendorDescriptor(
                Id: $"rp1210:{implementationName}:{deviceId}",
                VendorName: vendorName,
                DeviceName: description,
                DllPath: dllPath,
                Protocols: protocols,
                DeviceId: deviceId));
        }

        return result.OrderBy(static d => d.DeviceId).ToArray();
    }

    /// <summary>Parses an INI document into sections of ordered key/value pairs.</summary>
    public static IReadOnlyDictionary<string, List<(string Key, string Value)>> ParseSections(string iniText)
    {
        var sections = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
        string? current = null;

        foreach (var rawLine in iniText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == ';' || line[0] == '#')
                continue;

            if (line[0] == '[')
            {
                var close = line.IndexOf(']');
                if (close > 1)
                    current = line[1..close].Trim();
                continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0 || current is null)
                continue;

            var key = line[..eq].Trim();
            var value = Unquote(line[(eq + 1)..].Trim());

            if (!sections.TryGetValue(current, out var pairs))
            {
                pairs = new List<(string, string)>();
                sections[current] = pairs;
            }
            pairs.Add((key, value));
        }

        return sections;
    }

    /// <summary>
    /// Maps RP1210 protocol strings to the app's <see cref="Core.Enums.ProtocolType"/>. Unknown protocol
    /// strings are ignored; an empty list yields the default J1939/J1708/OBD2 set.
    /// </summary>
    public static IReadOnlyList<Core.Enums.ProtocolType> MapProtocols(IReadOnlyList<string> protocols)
    {
        if (protocols.Count == 0)
            return new[] { Core.Enums.ProtocolType.J1939, Core.Enums.ProtocolType.J1708, Core.Enums.ProtocolType.OBD2 };

        var result = new List<Core.Enums.ProtocolType>();
        foreach (var name in protocols)
        {
            switch (name.ToUpperInvariant())
            {
                case "J1708":
                case "J1587":
                    result.Add(Core.Enums.ProtocolType.J1708);
                    break;
                case "J1939":
                case "CAN":
                    result.Add(Core.Enums.ProtocolType.J1939);
                    break;
                case "OBD2":
                case "OBD":
                case "ISO15765":
                    result.Add(Core.Enums.ProtocolType.OBD2);
                    break;
            }
        }
        return result.Distinct().ToArray();
    }

    private static IReadOnlyList<short> ParseIdList(string value)
    {
        var ids = new List<short>();
        foreach (var part in value.Split(','))
        {
            if (short.TryParse(part.Trim(), out var id))
                ids.Add(id);
        }
        return ids;
    }

    private static string FirstValue(List<(string Key, string Value)> pairs, params string[] keys)
    {
        foreach (var key in keys)
        {
            var match = pairs.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(match.Value))
                return match.Value;
        }
        return "";
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1];
        return value;
    }
}
