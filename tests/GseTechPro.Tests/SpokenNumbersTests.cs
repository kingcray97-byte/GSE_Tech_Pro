using GseTechPro.Core.Speech;
using GseTechPro.Core.Units;
using Xunit;

namespace GseTechPro.Tests;

/// <summary>Phase 7.5d: number words in a transcript become digits only when they can mean just one number.</summary>
public sealed class SpokenNumbersTests
{
    [Theory]
    [InlineData("Reading is two thousand three hundred psi", "Reading is 2300 psi")]
    [InlineData("twenty three hundred psi", "2300 psi")]
    [InlineData("twenty-three hundred psi", "2300 psi")]
    [InlineData("twelve point four volts", "12.4 volts")]
    [InlineData("seven point five liters per minute", "7.5 liters per minute")]
    [InlineData("point five bar", "0.5 bar")]
    [InlineData("zero point two five bar", "0.25 bar")]
    [InlineData("one hundred and fifty psi", "150 psi")]
    [InlineData("three hundred five amps", "305 amps")]
    [InlineData("a hundred eighty degrees", "180 degrees")]
    [InlineData("fifteen hundred psi", "1500 psi")]
    [InlineData("2 thousand 300 psi", "2300 psi")]
    [InlineData("23 hundred psi", "2300 psi")]
    [InlineData("minus three degrees", "-3 degrees")]
    [InlineData("twelve point oh volts", "12.0 volts")]
    [InlineData("two thousand, three hundred psi", "2300 psi")]
    [InlineData("one volt", "1 volt")]
    public void UnambiguousWords_BecomeDigits(string heard, string expected) =>
        Assert.Equal(expected, SpokenNumbers.ToDigits(heard));

    [Theory]
    [InlineData("Reading is 2300 psi")] // digits are never touched
    [InlineData("Reading is 2,300 psi")]
    [InlineData("Reading is 12.4 volts")]
    [InlineData("twelve four volts")] // 12.4? 16? 124? never guessed
    [InlineData("two three hundred psi")]
    [InlineData("thirty forty psi")]
    [InlineData("12 four volts")]
    [InlineData("zero five bar")]
    [InlineData("hundred psi")] // no leading number
    [InlineData("Add note left hose is wet")]
    public void DigitsAndAmbiguousRuns_StayAsHeard(string heard) =>
        Assert.Equal(heard, SpokenNumbers.ToDigits(heard));

    [Fact]
    public void TrailingAnd_IsNotPartOfTheNumber() =>
        Assert.Equal("300 and the hose", SpokenNumbers.ToDigits("three hundred and the hose"));

    // What the tablet model (LFM3-Omni Q4_K_M) wrote on the CF-33 on 2026-11-30.
    [Theory]
    [InlineData("Reading is two thousand three hundred psi.", 2300, UnitConverter.Psi)]
    [InlineData("Reading is twelve point four volts at the battery.", 12.4, UnitConverter.Volt)]
    [InlineData("Reading is one hundred eighty degrees Fahrenheit.", 180, UnitConverter.Fahrenheit)]
    public void SpokenReadings_AreParsed(string heard, double value, string unit)
    {
        var c = VoiceCommands.Parse(heard);
        Assert.Equal(VoiceCommandKind.Reading, c.Kind);
        Assert.Equal(value, c.Value!.Value, 6);
        Assert.Equal(unit, c.Unit);
        Assert.Equal(heard, c.Heard); // the technician sees what was heard, and the value is read back before saving
    }

    [Theory]
    [InlineData("Reading is two thousand three hundred sites.")] // misheard unit (CF-33 run): refused, never guessed
    [InlineData("Reading is twelve four volts.")]
    [InlineData("Reading is twenty three hundred")] // no unit
    [InlineData("Is two thousand psi too high?")] // a question is never a reading
    public void AmbiguousOrIncompleteSpokenReadings_AreNotReadings(string heard) =>
        Assert.NotEqual(VoiceCommandKind.Reading, VoiceCommands.Parse(heard).Kind);
}
