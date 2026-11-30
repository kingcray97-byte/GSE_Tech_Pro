using GseTechPro.Devices.Discovery;

namespace GseTechPro.Devices.Host32.Rp1210;

/// <summary>
/// Reads the installed RP1210 adapters, per the TMC RP1210 install convention: the master
/// <c>%WINDIR%\RP121032.ini</c> lists implementation names under <c>[RP1210Support] APIImplementations</c>;
/// each name has its own <c>%WINDIR%\&lt;name&gt;.ini</c> describing its devices and protocols, and its
/// API DLL <c>&lt;name&gt;.dll</c> in the system directory. This host is 32-bit, so on x64 Windows the
/// system directory resolves to SysWOW64, where the 32-bit RP1210 DLLs live. The pure parsing lives
/// in <see cref="Rp1210IniParser"/> (AnyCPU, unit-tested); only file reads live here.
/// </summary>
public static class Rp1210Discovery
{
    /// <summary>Returns the master RP1210 INI path, or null when none is present.</summary>
    public static string? FindIniFile()
    {
        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(windowsDir))
            return null;
        var path = Path.Combine(windowsDir, "RP121032.ini");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Reads every installed implementation's devices (empty when RP1210 is not installed).</summary>
    public static IReadOnlyList<Rp1210VendorDescriptor> Discover()
    {
        var masterPath = FindIniFile();
        if (masterPath is null)
            return Array.Empty<Rp1210VendorDescriptor>();

        var windowsDir = Path.GetDirectoryName(masterPath)!;
        var result = new List<Rp1210VendorDescriptor>();
        foreach (var name in Rp1210IniParser.ParseApiImplementations(SafeRead(masterPath)))
        {
            var vendorIni = Path.Combine(windowsDir, name + ".ini");
            if (!File.Exists(vendorIni))
            {
                Console.WriteLine($"[Host32] RP1210 implementation '{name}' has no {name}.ini; skipped.");
                continue;
            }

            result.AddRange(Rp1210IniParser.ParseVendorIni(name, SafeRead(vendorIni), ResolveDll(name)));
        }
        return result;
    }

    /// <summary>The implementation's API DLL in the system directory, or the bare name for the loader to search.</summary>
    private static string ResolveDll(string implementationName)
    {
        var fileName = implementationName + ".dll";
        var inSystem = Path.Combine(Environment.SystemDirectory, fileName);
        return File.Exists(inSystem) ? inSystem : fileName;
    }

    private static string SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[Host32] Could not read {path}: {ex.Message}");
            return "";
        }
    }
}
