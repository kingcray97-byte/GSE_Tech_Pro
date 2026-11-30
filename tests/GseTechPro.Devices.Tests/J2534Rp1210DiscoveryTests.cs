using System.Runtime.Versioning;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Discovery;
using Microsoft.Win32;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Discovery/mapping tests for J2534 (registry convention) and RP1210 (INI convention). These exercise
/// the pure parsing paths (in the AnyCPU <c>GseTechPro.Devices</c> assembly) against fixtures, so they
/// need no hardware, no vendor DLL, and no x86 runtime. The actual registry/INI file read and vendor
/// DLL loading live in the x86 host and are integration-only.
/// </summary>
[SupportedOSPlatform("windows")]
public class J2534Rp1210DiscoveryTests
{
    // ---- J2534 registry parsing (SAE J2534-1 install convention) ----

    [Fact]
    public void J2534_Parse_ExtractsDescriptor()
    {
        (string KeyName, string DllPath, string? FriendlyName)[] entries =
        {
            ("Topdon", @"C:\Program Files (x86)\Topdon\RLink X3\j2534.dll", "TOPDON RLink X3"),
        };

        var devices = J2534RegistryParser.Parse(entries);

        var device = Assert.Single(devices);
        Assert.Equal("j2534:Topdon", device.Id);
        Assert.Equal("TOPDON RLink X3", device.Name);
        Assert.Equal(@"C:\Program Files (x86)\Topdon\RLink X3\j2534.dll", device.DllPath);
    }

    [Fact]
    public void J2534_Parse_SkipsEntryWithoutDllPath()
    {
        (string KeyName, string DllPath, string? FriendlyName)[] entries =
        {
            ("Broken", "", "No DLL"),
            ("Good", @"C:\j2534.dll", null),
        };

        var devices = J2534RegistryParser.Parse(entries);

        var device = Assert.Single(devices);
        Assert.Equal("j2534:Good", device.Id);
        Assert.Equal("Good", device.Name); // falls back to key name when no friendly name
    }

    // ---- J2534 registry discovery (x86 host view selection) ----

    /// <summary>
    /// The x86 host can only load 32-bit vendor DLLs, so device discovery must read only the 32-bit
    /// registry view (WOW6432Node). This test compares a 32-bit-only discovery against an explicit
    /// read of <see cref="RegistryView.Registry32"/>.
    /// </summary>
    [Fact]
    public void J2534_Discovery_Uses32BitViewOnly()
    {
        var from32 = new List<(string KeyName, string DllPath, string? FriendlyName)>();
        J2534RegistryDiscovery.CollectFromView(RegistryView.Registry32, from32);
        var expectedIds = J2534RegistryParser.Parse(from32).Select(d => d.Id).OrderBy(id => id);

        var actual = J2534RegistryDiscovery.Discover(RegistryView.Registry32);
        var actualIds = actual.Select(d => d.Id).OrderBy(id => id);

        Assert.Equal(expectedIds, actualIds);
    }

    /// <summary>
    /// When multiple registry views are supplied, duplicate device key names are deduplicated and
    /// the first view wins. This prevents a 64-bit DLL descriptor from shadowing its 32-bit
    /// counterpart on machines where both views contain the same device key.
    /// </summary>
    [Fact]
    public void J2534_Discovery_DeduplicatesByKeyName_FirstViewWins()
    {
        var from64 = new List<(string KeyName, string DllPath, string? FriendlyName)>();
        J2534RegistryDiscovery.CollectFromView(RegistryView.Registry64, from64);
        if (from64.Count == 0)
            return; // nothing to deduplicate on this machine

        var result = J2534RegistryDiscovery.Discover(RegistryView.Registry64, RegistryView.Registry32);

        // Every 64-bit key must be present, and any key shared with the 32-bit view must keep the
        // 64-bit DLL because the 64-bit view was supplied first.
        foreach (var (keyName, dllPath, _) in from64)
        {
            var device = result.Single(d => d.Id == $"j2534:{keyName}");
            Assert.Equal(dllPath, device.DllPath);
        }
    }

    [Fact]
    public void J2534_FirstNonBlank_SkipsEmptyDefaultValue()
    {
        // Installers often leave an empty default value beside FunctionLibrary; it must not win.
        Assert.Equal(@"C:\x\PassThru432.dll", J2534RegistryDiscovery.FirstNonBlank(@"C:\x\PassThru432.dll", ""));
        Assert.Equal(@"C:\x\a.dll", J2534RegistryDiscovery.FirstNonBlank("  ", null, @"C:\x\a.dll"));
        Assert.Equal("", J2534RegistryDiscovery.FirstNonBlank(null, ""));
    }

    // ---- RP1210 INI parsing (TMC RP1210 install convention) ----

    [Fact]
    public void Rp1210_ParseApiImplementations_ReadsMasterList()
    {
        const string master = """
            [RP1210Support]
            APIImplementations=NULN3R32, NULN2R32,,nuln2r32
            """;

        Assert.Equal(new[] { "NULN3R32", "NULN2R32" }, Rp1210IniParser.ParseApiImplementations(master));
    }

    [Fact]
    public void Rp1210_ParseApiImplementations_MissingSection_ReturnsEmpty()
    {
        Assert.Empty(Rp1210IniParser.ParseApiImplementations(""));
        Assert.Empty(Rp1210IniParser.ParseApiImplementations("[Other]\nAPIImplementations=X"));
    }

    private const string NexiqVendorIni = """
        [VendorInformation]
        Name=NEXIQ Technologies USB-Link 2
        ; comment line
        Devices=1,2,3
        Protocols=1,2,3

        [DeviceInformation1]
        DeviceID=1
        DeviceDescription=USB-Link 2,USB
        DeviceName=USBLINK

        [DeviceInformation2]
        DeviceID=2
        DeviceDescription=USB-Link 2,Bluetooth
        DeviceName=BTUSBLINK

        [DeviceInformation3]
        DeviceID=3
        DeviceName=WIFILINK

        [ProtocolInformation1]
        ProtocolString=J1939
        Devices=1,2,3

        [ProtocolInformation2]
        ProtocolString=J1708
        Devices=1,2

        [ProtocolInformation3]
        ProtocolString=ISO15765
        """;

    [Fact]
    public void Rp1210_ParseVendorIni_OneDescriptorPerDevice()
    {
        var devices = Rp1210IniParser.ParseVendorIni("NULN2R32", NexiqVendorIni, @"C:\Windows\SysWOW64\NULN2R32.dll");

        Assert.Equal(3, devices.Count);
        var usb = devices[0];
        Assert.Equal("rp1210:NULN2R32:1", usb.Id);
        Assert.Equal((short)1, usb.DeviceId);
        Assert.Equal("NEXIQ Technologies USB-Link 2", usb.VendorName);
        Assert.Equal("USB-Link 2,USB", usb.DeviceName);
        Assert.Equal(@"C:\Windows\SysWOW64\NULN2R32.dll", usb.DllPath);
        Assert.Equal(new[] { "J1939", "J1708", "ISO15765" }, usb.Protocols);

        Assert.Equal((short)2, devices[1].DeviceId);
        Assert.Equal("USB-Link 2,Bluetooth", devices[1].DeviceName);
    }

    [Fact]
    public void Rp1210_ParseVendorIni_ProtocolsFollowTheirDeviceLists()
    {
        var wifi = Rp1210IniParser.ParseVendorIni("NULN2R32", NexiqVendorIni, "NULN2R32.dll")
            .Single(d => d.DeviceId == 3);

        Assert.Equal("WIFILINK", wifi.DeviceName); // falls back to DeviceName without a description
        Assert.Equal(new[] { "J1939", "ISO15765" }, wifi.Protocols); // J1708 lists only devices 1,2
    }

    [Fact]
    public void Rp1210_ParseVendorIni_NoVendorSectionOrDll_ReturnsEmpty()
    {
        Assert.Empty(Rp1210IniParser.ParseVendorIni("X", "", "X.dll"));
        Assert.Empty(Rp1210IniParser.ParseVendorIni("X", "[DeviceInformation1]\nDeviceID=1", "X.dll"));
        Assert.Empty(Rp1210IniParser.ParseVendorIni("X", NexiqVendorIni, ""));
    }

    // ---- RP1210 protocol-string mapping ----

    [Fact]
    public void Rp1210_MapProtocols_MapsKnownAndSkipsUnknown()
    {
        var mapped = Rp1210IniParser.MapProtocols(new[] { "J1708", "CAN", "ISO15765", "GM_UART" });

        Assert.Equal(new[] { ProtocolType.J1708, ProtocolType.J1939, ProtocolType.OBD2 }, mapped);
    }

    [Fact]
    public void Rp1210_MapProtocols_EmptyDefaultsToAllThree()
    {
        var mapped = Rp1210IniParser.MapProtocols(Array.Empty<string>());

        Assert.Equal(new[] { ProtocolType.J1939, ProtocolType.J1708, ProtocolType.OBD2 }, mapped);
    }
}
