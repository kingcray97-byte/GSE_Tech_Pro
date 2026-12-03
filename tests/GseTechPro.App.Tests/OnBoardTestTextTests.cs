using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>The Onboard Test page must say what the vehicle answered, never "started" without a 48 reply.</summary>
public class OnBoardTestTextTests
{
    [Fact]
    public void Support_Null_SaysObdOnly()
    {
        Assert.Contains("OBD II only", MainShellViewModel.OnBoardTestSupportSummary(null));
    }

    [Fact]
    public void Support_NoEcu_SaysNotOffered()
    {
        var text = MainShellViewModel.OnBoardTestSupportSummary(new OnBoardTestSupportReport());

        Assert.Contains("does not offer on-board tests", text);
    }

    [Fact]
    public void Support_ListsTestsPerEcu_AndBadgesSimulated()
    {
        var text = MainShellViewModel.OnBoardTestSupportSummary(new OnBoardTestSupportReport
        {
            IsSimulated = true,
            Ecus = new[] { new OnBoardTestSupport { Ecu = "ECU 7E8", TestIds = new byte[] { 0x01 } } },
        });

        Assert.StartsWith("SIMULATED", text);
        Assert.Contains("ECU 7E8: $01 EVAP system leak test", text);
    }

    [Fact]
    public void Outcome_NoReply_SaysNotStarted()
    {
        var text = MainShellViewModel.OnBoardTestOutcomeText(new OnBoardTestResult { TestId = ObdOnBoardTestIds.EvapLeakTest });

        Assert.Contains("No ECU answered", text);
        Assert.Contains("not started", text);
    }

    [Fact]
    public void Outcome_Refused_SaysNotStarted_WithNrc()
    {
        var text = MainShellViewModel.OnBoardTestOutcomeText(new OnBoardTestResult
        {
            TestId = ObdOnBoardTestIds.EvapLeakTest,
            Replies = new[] { new OnBoardTestEcuReply { Ecu = "ECU 7E8", NegativeResponseCode = 0x22, Detail = "Refused: 7F 08 22." } },
        });

        Assert.StartsWith("Test not started.", text);
        Assert.Contains("7F 08 22", text);
    }

    [Fact]
    public void Outcome_Accepted_PointsToManufacturerProcedure()
    {
        var text = MainShellViewModel.OnBoardTestOutcomeText(new OnBoardTestResult
        {
            TestId = ObdOnBoardTestIds.EvapLeakTest,
            Replies = new[] { new OnBoardTestEcuReply { Ecu = "ECU 7E8", Accepted = true, Detail = "Accepted EVAP system leak test (48 01)." } },
        });

        Assert.Contains("48 01", text);
        Assert.Contains("manufacturer's leak test procedure", text);
    }
}
