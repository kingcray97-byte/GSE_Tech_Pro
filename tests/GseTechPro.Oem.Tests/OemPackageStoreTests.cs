using System.Text;
using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.Oem.Tests;

public class OemPackageStoreTests
{
    private static OemPackageStore NewStore(TempDir dir) =>
        new(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));

    private static string Zip(TempDir dir, PackageBuilder b, string name = "p") =>
        b.BuildZip(dir.File($"{name}-{b.Id}-{b.Version}.gseoem"));

    [Fact]
    public async Task Install_UnpacksToVersionedDirectory_AndIsListed()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var events = new List<OemPackagesChangedEventArgs>();
        store.PackagesChanged += (_, e) => events.Add(e);

        var info = await store.InstallAsync(Zip(dir, PackageBuilder.Default()));

        Assert.Equal("test.fake", info.Id);
        Assert.True(info.IsActive);
        Assert.Equal(Path.Combine(dir.Path, "root", "test.fake", "0.1.0"), info.InstallPath);
        Assert.True(File.Exists(Path.Combine(info.InstallPath, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(info.InstallPath, "dtcs.json")));
        Assert.Single(store.List());
        Assert.Equal(new SemanticVersion(0, 1, 0), store.Get("test.fake")!.Version);
        Assert.Equal("installed", Assert.Single(events).Reason);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "root", ".tmp")) &&
                     Directory.EnumerateFileSystemEntries(Path.Combine(dir.Path, "root", ".tmp")).Any());
    }

    [Fact]
    public async Task Install_FromDirectory_Works()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var path = PackageBuilder.Default().BuildDirectory(dir.File("src-pkg"));
        var info = await store.InstallAsync(path);
        Assert.Equal("0.1.0", info.Version.ToString());
    }

    [Fact]
    public async Task Install_InvalidPackage_ThrowsAndLeavesNothing()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var b = PackageBuilder.Default();
        var data = (byte[])b.Files["dtcs.json"].Clone();
        data[data.Length / 2] ^= 1;
        b.TamperAfterHash["dtcs.json"] = data;

        var ex = await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(Zip(dir, b)));
        Assert.Contains("SHA-256", ex.Message);
        Assert.Empty(store.List());
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "root", "test.fake")));
    }

    [Fact]
    public async Task Install_SameVersionTwice_IsIdempotent()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var path = Zip(dir, PackageBuilder.Default());
        await store.InstallAsync(path);
        var events = 0;
        store.PackagesChanged += (_, _) => events++;

        var again = await store.InstallAsync(path);

        Assert.Equal("0.1.0", again.Version.ToString());
        Assert.Equal(0, events);
        Assert.Single(store.List());
    }

    [Fact]
    public async Task Install_SameVersionDifferentContent_IsRefused()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default()));
        var changed = PackageBuilder.Default().SetDtcs(new OemDtc { DisplayCode = "FAKE-9999", Description = "different" });

        var ex = await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(Zip(dir, changed, "changed")));
        Assert.Contains("different contents", ex.Message);
    }

    [Fact]
    public async Task Upgrade_KeepsPreviousVersion_AndRollbackRestoresIt()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: "0.1.0")));
        var upgraded = await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: "0.2.0")));

        Assert.Equal("0.2.0", upgraded.Version.ToString());
        Assert.Equal("0.1.0", upgraded.PreviousVersion);
        Assert.True(Directory.Exists(store.GetInstallPath("test.fake", new SemanticVersion(0, 1, 0))));
        var list = store.List();
        Assert.Equal(2, list.Count);
        Assert.Single(list, i => i.IsActive);

        await store.RollbackAsync("test.fake");

        Assert.Equal("0.1.0", store.Get("test.fake")!.Version.ToString());
        Assert.Equal("0.2.0", store.Get("test.fake")!.PreviousVersion);

        await store.RollbackAsync("test.fake"); // toggles forward again; nothing is lost
        Assert.Equal("0.2.0", store.Get("test.fake")!.Version.ToString());
    }

    [Fact]
    public async Task Upgrade_PrunesVersionsOlderThanPrevious()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        foreach (var v in new[] { "0.1.0", "0.2.0", "0.3.0" })
            await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: v)));

        Assert.False(Directory.Exists(store.GetInstallPath("test.fake", new SemanticVersion(0, 1, 0))));
        Assert.True(Directory.Exists(store.GetInstallPath("test.fake", new SemanticVersion(0, 2, 0))));
        Assert.True(Directory.Exists(store.GetInstallPath("test.fake", new SemanticVersion(0, 3, 0))));
    }

    [Fact]
    public async Task Rollback_WithoutPrevious_IsNoOp()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default()));
        var events = 0;
        store.PackagesChanged += (_, _) => events++;

        await store.RollbackAsync("test.fake");
        await store.RollbackAsync("not.installed");

        Assert.Equal(0, events);
        Assert.Equal("0.1.0", store.Get("test.fake")!.Version.ToString());
    }

    [Fact]
    public async Task Downgrade_IsRefused_UnlessExplicit()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: "0.2.0")));
        var old = Zip(dir, PackageBuilder.Default(version: "0.1.0"));

        var ex = await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(old));
        Assert.Contains("downgrade", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("0.2.0", store.Get("test.fake")!.Version.ToString());

        var info = await store.InstallAsync(old, new OemInstallOptions { AllowDowngrade = true });
        Assert.Equal("0.1.0", info.Version.ToString());
        Assert.Equal("0.2.0", info.PreviousVersion);
    }

    [Fact]
    public async Task Remove_IsSoft_KeepsDirectory_AndRollbackReactivates()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var info = await store.InstallAsync(Zip(dir, PackageBuilder.Default()));
        var reasons = new List<string>();
        store.PackagesChanged += (_, e) => reasons.Add(e.Reason);

        await store.RemoveAsync("test.fake");

        Assert.Null(store.Get("test.fake"));
        Assert.True(Directory.Exists(info.InstallPath));
        Assert.DoesNotContain(store.List(), i => i.IsActive);
        Assert.Empty(store.FindDtcByCode("FAKE-0001"));

        await store.RollbackAsync("test.fake");
        Assert.NotNull(store.Get("test.fake"));
        Assert.NotEmpty(store.FindDtcByCode("FAKE-0001"));
        Assert.Equal(new[] { "removed", "rolled back" }, reasons);
    }

    [Fact]
    public async Task State_SurvivesNewStoreInstance()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: "0.1.0")));
        await store.InstallAsync(Zip(dir, PackageBuilder.Default(version: "0.2.0")));

        var reopened = NewStore(dir);

        var info = reopened.Get("test.fake")!;
        Assert.Equal("0.2.0", info.Version.ToString());
        Assert.Equal("0.1.0", info.PreviousVersion);
        Assert.NotEmpty(reopened.SearchDtcs("hydraulic")); // index rebuilds/uses file lazily
    }

    [Fact]
    public async Task Remove_NeverTouchesFilesOutsidePackageTree()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("user-data.txt"), "keep");
        var store = NewStore(dir);
        await store.InstallAsync(Zip(dir, PackageBuilder.Default()));
        await store.RemoveAsync("test.fake");
        Assert.True(File.Exists(dir.File("user-data.txt")));
    }

    [Fact]
    public async Task Concurrent_Installs_AreSerialized()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var paths = new[] { "0.1.0", "0.2.0", "0.3.0" }.Select(v => Zip(dir, PackageBuilder.Default(version: v))).ToArray();
        await Task.WhenAll(paths.Select(p => store.InstallAsync(p, new OemInstallOptions { AllowDowngrade = true })));
        Assert.NotNull(store.Get("test.fake"));
    }
}

public class OemPackageIndexTests
{
    private static OemPackageStore NewStore(TempDir dir) =>
        new(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));

    [Fact]
    public async Task ExactLookup_ByDisplayCode_IsCaseInsensitive()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));

        var hit = store.FindDtc("test.fake", "fake-0001");

        Assert.NotNull(hit);
        Assert.Equal("FAKE-0001", hit!.DisplayCode);
        Assert.Equal("Fake hydraulic pressure low", hit.Description);
        Assert.Equal("transmission", hit.System);
        Assert.Equal(OemPackageKeys.DtcKey("test.fake", "FAKE-0001"), hit.Key);
        Assert.Null(store.FindDtc("test.fake", "NOPE-1"));
        Assert.Null(store.FindDtc("other.pkg", "FAKE-0001"));
    }

    [Fact]
    public async Task SharedNumericCode_DoesNotCollide()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));

        Assert.Equal("Fake hydraulic pressure low", store.FindDtc("test.fake", "FAKE-0001")!.Description);
        Assert.Equal("Fake sensor circuit open", store.FindDtc("test.fake", "FAKE-0002")!.Description);
    }

    [Fact]
    public async Task SameDisplayCode_InTwoPackages_IsKeyedByPackage()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default("pkg.a").BuildZip(dir.File("a.gseoem")));
        var other = PackageBuilder.Default("pkg.b").SetDtcs(new OemDtc { DisplayCode = "FAKE-0001", Description = "Other package text" });
        await store.InstallAsync(other.BuildZip(dir.File("b.gseoem")));

        var hits = store.FindDtcByCode("FAKE-0001");

        Assert.Equal(2, hits.Count);
        Assert.Equal("Other package text", store.FindDtc("pkg.b", "FAKE-0001")!.Description);
        Assert.Equal("Fake hydraulic pressure low", store.FindDtc("pkg.a", "FAKE-0001")!.Description);
    }

    [Fact]
    public async Task FullTextSearch_FindsByWords_AndPrefix_AndScopes()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default("pkg.a").BuildZip(dir.File("a.gseoem")));
        await store.InstallAsync(PackageBuilder.Default("pkg.b").BuildZip(dir.File("b.gseoem")));

        Assert.Equal(2, store.SearchDtcs("hydraulic pressure").Count);
        Assert.Single(store.SearchDtcs("hydraulic pressure", "pkg.a"));
        Assert.Equal(2, store.SearchDtcs("hydra").Count);
        Assert.Equal("FAKE-0003", store.SearchDtcs("temperature high", "pkg.a").Single().DisplayCode);
        Assert.Empty(store.SearchDtcs("nonexistentword"));
        Assert.Empty(store.SearchDtcs("   "));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("AND OR NOT")]
    [InlineData("a* ) (")]
    [InlineData("col:umn -x NEAR(")]
    public async Task SearchText_IsSanitized(string text)
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var ex = Record.Exception(() => store.SearchDtcs(text));
        Assert.Null(ex);
    }

    [Fact]
    public async Task PidSearch_AndLookup_Work()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));

        var pid = store.FindPid("test.fake", "fake_pid_2");
        Assert.NotNull(pid);
        Assert.Equal("C", pid!.Unit);
        Assert.Equal(-40, pid.Offset);
        Assert.Equal("fake_pid_1", store.SearchPids("output speed").Single().PidId);
        Assert.Equal(2, store.SearchPids("fake").Count);
    }

    [Fact]
    public async Task Upgrade_SwitchesIndexToNewVersion_AndRollbackSwitchesBack()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default(version: "0.1.0").BuildZip(dir.File("a.gseoem")));
        var v2 = PackageBuilder.Default(version: "0.2.0").SetDtcs(new OemDtc { DisplayCode = "FAKE-0001", Description = "Updated text" });
        await store.InstallAsync(v2.BuildZip(dir.File("b.gseoem")));

        Assert.Equal("Updated text", store.FindDtc("test.fake", "FAKE-0001")!.Description);
        Assert.Equal("0.2.0", store.FindDtc("test.fake", "FAKE-0001")!.Version.ToString());
        Assert.Null(store.FindDtc("test.fake", "FAKE-0002"));

        await store.RollbackAsync("test.fake");

        Assert.Equal("Fake hydraulic pressure low", store.FindDtc("test.fake", "FAKE-0001")!.Description);
        Assert.NotNull(store.FindDtc("test.fake", "FAKE-0002"));
    }

    [Fact]
    public async Task DeletedIndex_IsRebuiltLazily()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        Assert.NotNull(store.FindDtc("test.fake", "FAKE-0001"));

        File.Delete(store.Index.DatabasePath);
        var reopened = NewStore(dir);

        Assert.NotNull(await reopened.FindDtcAsync("test.fake", "FAKE-0001"));
        Assert.Single(await reopened.SearchDtcsAsync("circuit open"));
    }

    [Fact]
    public async Task Index_IsOwnFile_UnderRoot()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        Assert.Equal(Path.Combine(dir.Path, "root", "oem-index.db"), store.Index.DatabasePath);
        Assert.True(File.Exists(store.Index.DatabasePath));
    }

    [Fact]
    public void BuildMatch_QuotesTermsAndDropsOperators()
    {
        Assert.Equal("\"Hydraulic\"* \"pressure\"*", OemPackageIndex.BuildMatch("Hydraulic, pressure!"));
        Assert.Null(OemPackageIndex.BuildMatch("***"));
    }
}

