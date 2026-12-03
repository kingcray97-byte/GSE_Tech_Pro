using GseTechPro.App.ViewModels;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>The banner after a clear must say what the vehicle did, never "cleared" by default.</summary>
public class ClearOutcomeTextTests
{
    [Fact]
    public void Refusal_SaysNotCleared()
    {
        var text = MainShellViewModel.ClearOutcomeText("The vehicle refused the clear: ECU 7E8 answered 7F 04 22.", Array.Empty<DtcReadout>(), simulated: false);

        Assert.StartsWith("DTCs NOT cleared:", text);
        Assert.Contains("7F 04 22", text);
    }

    [Fact]
    public void Accepted_ButCodeReportedAgain_SaysSo()
    {
        var after = new[]
        {
            new DtcReadout { Code = "P0299", Protocol = ProtocolType.OBD2, Status = DtcStatus.Active },
            new DtcReadout { Code = "P0299", Protocol = ProtocolType.OBD2, Status = DtcStatus.Pending },
        };

        var text = MainShellViewModel.ClearOutcomeText(null, after, simulated: false);

        Assert.Contains("still reports P0299", text);
        Assert.DoesNotContain("P0299, P0299", text);
    }

    [Fact]
    public void Accepted_AndNothingReported_SaysCleared()
    {
        var stored = new[] { new DtcReadout { Code = "P0101", Protocol = ProtocolType.OBD2, Status = DtcStatus.Stored } };

        Assert.StartsWith("Active and Pending DTCs cleared", MainShellViewModel.ClearOutcomeText(null, stored, simulated: false));
    }
}
