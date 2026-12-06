using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.Oem.Tests;

/// <summary>Several packages matching one vehicle: the first leads, the others fill DTC text (fake data).</summary>
public class OemCompanionPackagesTests
{
    private static VehicleProfile Profile(string make = "FakeMake") =>
        new() { Make = make, Year = 2020, Region = VehicleRegion.HeavyDuty };

    private static async Task<PackageOemModuleSet> InstallAsync(TempDir dir, params PackageBuilder[] packages)
    {
        var loader = new OemPackageLoader(PackageBuilder.Engine);
        var store = new OemPackageStore(dir.File("root"), loader);
        foreach (var b in packages)
            await store.InstallAsync(b.BuildZip(dir.File(b.Id + ".gseoem")));
        var set = new PackageOemModuleSet();
        set.Update(store.List().Select(i => new PackageOemModule(
            store.GetActiveManifests().Single(m => m.Id == i.Id), i.InstallPath, loader)));
        return set;
    }

    private static PackageBuilder Lead()
    {
        var b = PackageBuilder.Default("fake.lead");
        b.Name = "Fake lead";
        b.Priority = 10;
        return b;
    }

    private static PackageBuilder Split(string id, string make, params OemDtc[] dtcs)
    {
        var b = PackageBuilder.Default(id);
        b.Name = id;
        b.Match = new OemMatchRules { Makes = new[] { make } };
        b.SetDtcs(dtcs);
        return b;
    }

    [Fact]
    public async Task Companions_FillMissingDtcText_InResolutionOrder()
    {
        using var dir = new TempDir();
        var set = await InstallAsync(dir,
            Lead(),
            Split("fake.body", "FakeMake",
                new OemDtc { DisplayCode = "FAKE-B001", Description = "Fake body circuit" },
                new OemDtc { DisplayCode = "FAKE-0003", Description = "Fake temperature high" }),
            Split("fake.other", "OtherMake", new OemDtc { DisplayCode = "FAKE-C001", Description = "Other make only" }));

        await set.LoadAsync(Profile(), new FakeAdapter("ecu-a"));
        var session = set.ActiveSession!;

        Assert.Equal("fake.lead", session.PackageId);
        Assert.Equal("fake.body", Assert.Single(session.Companions).PackageId);

        var body = session.FindDtc("fake-b001")!;
        Assert.Equal("Fake body circuit", body.Dtc.Description);
        Assert.Equal("fake.body", body.Source.PackageId);
        Assert.Empty(body.DifferingPackages);

        var same = session.FindDtc("FAKE-0003")!;
        Assert.Equal("fake.lead", same.Source.PackageId);
        Assert.Empty(same.DifferingPackages);

        Assert.Null(session.FindDtc("FAKE-C001"));
        Assert.Null(session.LookupDtc("FAKE-B001")); // the lead's own table is unchanged
    }

    [Fact]
    public async Task DifferentWording_IsListed_NotHidden()
    {
        using var dir = new TempDir();
        var set = await InstallAsync(dir,
            Lead(),
            Split("fake.alt", "FakeMake", new OemDtc { DisplayCode = "FAKE-0001", Description = "Fake wording from another module" }));

        await set.LoadAsync(Profile(), new FakeAdapter());
        var match = set.ActiveSession!.FindDtc("FAKE-0001")!;

        Assert.Equal("Fake hydraulic pressure low", match.Dtc.Description);
        Assert.Equal(new[] { "fake.alt" }, match.DifferingPackages);
    }

    [Fact]
    public async Task BlankLeadText_FallsThroughToCompanionText()
    {
        using var dir = new TempDir();
        var lead = Lead().SetDtcs(new OemDtc { DisplayCode = "FAKE-0009", Description = "  " });
        var set = await InstallAsync(dir,
            lead,
            Split("fake.alt", "FakeMake", new OemDtc { DisplayCode = "FAKE-0009", Description = "Fake companion text" }));

        await set.LoadAsync(Profile(), new FakeAdapter());
        var match = set.ActiveSession!.FindDtc("FAKE-0009")!;

        Assert.Equal("fake.alt", match.Source.PackageId);
        Assert.Empty(match.DifferingPackages);
    }

    [Fact]
    public async Task CompanionThatFailsToOpen_IsSkipped()
    {
        using var dir = new TempDir();
        var set = await InstallAsync(dir, Lead());
        var broken = new PackageOemModule(Split("fake.broken", "FakeMake").BuildManifest(), dir.File("missing"));
        set.Update(set.Modules.Append(broken));

        await set.LoadAsync(Profile(), new FakeAdapter());

        Assert.Equal("fake.lead", set.ActiveSession!.PackageId);
        Assert.Empty(set.ActiveSession.Companions);
    }

    [Fact]
    public async Task SinglePackage_HasNoCompanions()
    {
        using var dir = new TempDir();
        var set = await InstallAsync(dir, Lead());
        await set.LoadAsync(Profile(), new FakeAdapter());
        Assert.Empty(set.ActiveSession!.Companions);
        Assert.Equal("Fake hydraulic pressure low", set.ActiveSession.FindDtc("FAKE-0001")!.Dtc.Description);
    }
}
