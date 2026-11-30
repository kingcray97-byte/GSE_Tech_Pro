using System.Runtime.Versioning;
using GseTechPro.Devices.Host32.J2534;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>Protocol IDs passed to PassThruConnect must match SAE J2534-1 exactly.</summary>
[SupportedOSPlatform("windows")]
public class J2534ProtocolIdTests
{
    [Theory]
    [InlineData(J2534Protocol.J1850Vpw, 0x01u)]
    [InlineData(J2534Protocol.J1850Pwm, 0x02u)]
    [InlineData(J2534Protocol.Iso9141, 0x03u)]
    [InlineData(J2534Protocol.Iso14230, 0x04u)]
    [InlineData(J2534Protocol.Can, 0x05u)]
    [InlineData(J2534Protocol.Iso15765, 0x06u)]
    public void Protocol_ids_match_J2534_1(uint actual, uint expected) => Assert.Equal(expected, actual);
}
