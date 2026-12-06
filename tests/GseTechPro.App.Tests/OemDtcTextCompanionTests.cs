using GseTechPro.App.Services;
using GseTechPro.Core.Contracts;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>DTC row text when several packages match one vehicle (fake data).</summary>
public class OemDtcTextCompanionTests
{
    private static OemPackageSession Pkg(string id, params OemDtc[] dtcs) => new()
    {
        PackageId = id,
        PackageName = id,
        Version = SemanticVersion.Parse("0.1.0"),
        Tier = 0,
        Dtcs = dtcs.ToDictionary(d => d.DisplayCode, StringComparer.OrdinalIgnoreCase),
    };

    private static OemPackageSession Lead() =>
        Pkg("fake-p", new OemDtc { DisplayCode = "P0001", Description = "Fake powertrain text", Source = "fake p.1" }) with
        {
            Companions = new[]
            {
                Pkg("fake-b", new OemDtc { DisplayCode = "B0001", Description = "Fake body text" }),
                Pkg("fake-p2", new OemDtc { DisplayCode = "P0001", Description = "Fake other module text" }),
            },
        };

    [Fact]
    public void CompanionText_IsUsed_AndCitesTheCompanion()
    {
        var result = OemDtcText.Resolve(Lead(), "B0001")!;
        Assert.True(result.HasPackageText);
        Assert.Equal("Fake body text", result.Description);
        Assert.Equal("fake-b v0.1.0 (DTC only)", result.Citation);
    }

    [Fact]
    public void DifferentWording_IsNamedInTheCitation()
    {
        var result = OemDtcText.Resolve(Lead(), "P0001")!;
        Assert.Equal("Fake powertrain text", result.Description);
        Assert.Equal("fake-p v0.1.0 (DTC only) — fake p.1 · worded differently in: fake-p2", result.Citation);
    }

    [Fact]
    public void UnknownCode_NamesTheLeadPackage()
    {
        var result = OemDtcText.Resolve(Lead(), "U9999")!;
        Assert.False(result.HasPackageText);
        Assert.Equal("no description in package fake-p", result.Note);
    }

    [Fact]
    public void SessionLabel_CountsCompanions()
    {
        Assert.Equal("fake-p v0.1.0 (DTC only) + 2 more", OemDtcText.SessionLabel(Lead()));
        Assert.Equal("fake-b v0.1.0 (DTC only)", OemDtcText.SessionLabel(Pkg("fake-b")));
    }
}
