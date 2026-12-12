using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.Devices.Tests;

public class VinDecoderTests
{
    [Fact]
    public void Decode_ValidHondaVIN_ReturnsExpectedProfile()
    {
        var result = VinDecoder.Decode("1HGCM82633A004352");

        Assert.NotNull(result);
        Assert.Equal("Honda", result!.Make);
        Assert.Equal(VehicleRegion.Domestic, result.Region);
        Assert.Equal(2003, result.Year);
        Assert.Null(result.Engine);
    }

    [Fact]
    public void Decode_BadCheckDigit_ReturnsNull()
    {
        // Changed position 9 from '3' to '4', breaking the North-American check digit.
        Assert.Null(VinDecoder.Decode("1HGCM82634A004352"));
    }

    [Fact]
    public void Decode_UnknownWmiNonNorthAmerican_ReturnsNullMakeButProfile()
    {
        // 'S' = European, so check digit is skipped; WMI 'SZZ' is not in the dictionary.
        var result = VinDecoder.Decode("SZZCM82633A004352");

        Assert.NotNull(result);
        Assert.Null(result!.Make);
        Assert.Equal(VehicleRegion.European, result.Region);
        Assert.Equal(2003, result.Year);
        Assert.Null(result.Engine);
    }

    [Fact]
    public void Decode_InvalidLength_ReturnsNull()
    {
        Assert.Null(VinDecoder.Decode("1HGCM82633A00435")); // 16 chars
    }

    [Theory]
    [InlineData("1HGCM826I3A004352")] // 'I'
    [InlineData("1HGCM826O3A004352")] // 'O'
    [InlineData("1HGCM826Q3A004352")] // 'Q'
    public void Decode_InvalidCharacter_ReturnsNull(string vin)
    {
        Assert.Null(VinDecoder.Decode(vin));
    }

    [Theory]
    [InlineData("1HGCM8B67AA004352", 2010)] // year code 'A', letter in position 7
    [InlineData("1HGCM82633A004352", 2003)] // year code '3'
    public void Decode_YearCode_DisambiguatesCorrectly(string vin, int expectedYear)
    {
        var result = VinDecoder.Decode(vin);

        Assert.NotNull(result);
        Assert.Equal(expectedYear, result!.Year);
    }

    [Fact]
    public void Decode_SimulatorVIN_ReturnsEuropeanWithNoMakeOrYear()
    {
        var result = VinDecoder.Decode("SIMULATED00000001");

        Assert.NotNull(result);
        Assert.Null(result!.Make);
        Assert.Equal(VehicleRegion.European, result.Region);
        Assert.Null(result.Year);
        Assert.Null(result.Engine);
    }

    [Fact]
    public void Decode_SevenPrefixedNorthAmericanVIN_ReturnsDomesticAndMake()
    {
        // '7' is a valid North-American WMI range (SAE). 7SA = Tesla.
        var result = VinDecoder.Decode("7SAFH2FH4J7123456");

        Assert.NotNull(result);
        Assert.Equal("Tesla", result!.Make);
        Assert.Equal(VehicleRegion.Domestic, result.Region);
        Assert.Equal(2018, result.Year);
    }

    [Fact]
    public void Decode_KiaWmi_ReturnsKia()
    {
        // KND is a Kia WMI and must not be shadowed by a duplicate Hyundai entry.
        var result = VinDecoder.Decode("KNDAB6K13G1234567");

        Assert.NotNull(result);
        Assert.Equal("Kia", result!.Make);
        Assert.Equal(VehicleRegion.Asian, result.Region);
        Assert.Equal(2016, result.Year);
    }

    [Theory]
    [InlineData("1J4FF68S0TL123456", "Jeep", 1996)]      // digit in position 7: not 2026
    [InlineData("1J4FF68S7VL123456", "Jeep", 1997)]
    [InlineData("1FTFW1ET1XF123456", "Ford", null)]      // letter in position 7 with a 1999 / 2029 code: contradiction
    [InlineData("5UXWX7C57BA123456", "BMW", 2011)]
    [InlineData("4T1BF1FK1HU123456", "Toyota", 2017)]
    public void Decode_LightDutyYear_UsesPosition7(string vin, string make, int? year)
    {
        var result = VinDecoder.Decode(vin)!;
        Assert.Equal(make, result.Make);
        Assert.Equal(year, result.Year);
        Assert.Equal(VehicleRegion.Domestic, result.Region);
    }

    [Theory]
    [InlineData("1C4RJFAG6FC123456", "Jeep")]
    [InlineData("2C3CDXBG8CH123456", "Dodge")]
    [InlineData("1C6RR7LT2DS123456", "Ram")]
    [InlineData("1C3LC46K89N123456", "Chrysler")] // 2009: the prefix was Chrysler only
    public void Decode_ChryslerGroup_SeparatesTheBrands(string vin, string make) =>
        Assert.Equal(make, VinDecoder.Decode(vin)!.Make);

    [Theory]
    [InlineData("4V4NC9EH7GN123456", "Volvo", VehicleRegion.HeavyDuty)]
    [InlineData("1XKAD49X87J123456", "Kenworth", VehicleRegion.HeavyDuty)]
    [InlineData("3AKJGLDRXJS123456", "Freightliner", VehicleRegion.HeavyDuty)]
    [InlineData("YV1ZZZZZ0E1123456", "Volvo", VehicleRegion.European)]
    [InlineData("SJAZZZZZ0HC123456", "Bentley", VehicleRegion.European)]
    [InlineData("6G2ZZZZZ05L123456", "Pontiac", VehicleRegion.Asian)]
    [InlineData("9BWZZZZZ0ET123456", "Volkswagen", VehicleRegion.Domestic)]
    [InlineData("KMTZZZZZ0LU123456", "Genesis", VehicleRegion.Asian)]
    [InlineData("SARZZZZZ0YD123456", null, VehicleRegion.European)] // Rover, not Land Rover
    public void Decode_MakeAndRegion(string vin, string? make, VehicleRegion region)
    {
        var result = VinDecoder.Decode(vin)!;
        Assert.Equal(make, result.Make);
        Assert.Equal(region, result.Region);
    }
}
