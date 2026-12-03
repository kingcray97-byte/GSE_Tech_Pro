using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>OBD Monitors page text: what the vehicle reported, with legacy raw values called out.</summary>
public class MonitorTestsTextTests
{
    [Fact]
    public void Summary_Null_SaysObdOnly()
    {
        Assert.Contains("OBD II only", MainShellViewModel.MonitorTestsSummary(null));
    }

    [Fact]
    public void Summary_NoResults_SaysNoneReported()
    {
        Assert.Contains("no monitor test results", MainShellViewModel.MonitorTestsSummary(new MonitorTestReport { IsCan = true }));
    }

    [Fact]
    public void Summary_CountsFailures()
    {
        var text = MainShellViewModel.MonitorTestsSummary(new MonitorTestReport
        {
            IsCan = true,
            Results = new[] { new MonitorTestResult { Passed = true }, new MonitorTestResult { Passed = false } },
        });

        Assert.Equal("2 test result(s), 1 outside the ECU's limits.", text);
    }

    [Fact]
    public void Summary_Legacy_SaysValuesAreRaw()
    {
        var text = MainShellViewModel.MonitorTestsSummary(new MonitorTestReport
        {
            IsCan = false,
            Results = new[] { new MonitorTestResult { Passed = true } },
        });

        Assert.Contains("raw values", text);
    }

    [Fact]
    public void Row_RawValue_HasRawUnit_AndLegacyCid()
    {
        var row = new MonitorTestRowViewModel(
            new MonitorTestResult { Ecu = "ECU $10", TestId = 0x01, ComponentId = 0x01, Value = 64, Max = 80, Passed = true, MonitorName = "Standard test" },
            isSimulated: false, isDarkTheme: false, isSunlightMode: false);

        Assert.Equal("raw", row.Unit);
        Assert.Equal("$01 / CID $01", row.TestId);
        Assert.Equal("", row.Min);
        Assert.Equal("Pass", row.ResultText);
    }
}
