using System.Text;
using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.Oem.Tests;

/// <summary>
/// Packages that ship with setup ({app}\oem-packages) are installed at startup by fixed rules, so a technician's
/// remove or roll back always wins over what ships.
/// </summary>
public class OemBundledPackageSyncTests
{
    private static OemPackageStore NewStore(TempDir dir) =>
        new(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));

    private static string Bundle(TempDir dir, PackageBuilder b)
    {
        var folder = dir.File("bundled");
        Directory.CreateDirectory(folder);
        return b.BuildZip(Path.Combine(folder, $"{b.Id}-{b.Version}.gseoem"));
    }

    private static string Loose(TempDir dir, PackageBuilder b) =>
        b.BuildZip(dir.File($"loose-{b.Id}-{b.Version}.gseoem"));

    [Fact]
    public async Task NewTablet_InstallsEveryBundledPackage_NewestFileOnly()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        Bundle(dir, PackageBuilder.Default("test.a", "0.1.0"));
        Bundle(dir, PackageBuilder.Default("test.a", "0.2.0"));
        Bundle(dir, PackageBuilder.Default("test.b", "1.0.0"));

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Equal(new[] { "test.a 0.2.0", "test.b 1.0.0" }, result.Installed.Select(i => $"{i.PackageId} {i.Version}"));
        Assert.Empty(result.Problems);
        Assert.Equal("0.2.0", store.Get("test.a")!.Version.ToString());
        Assert.Null(store.Get("test.a")!.PreviousVersion); // 0.1.0 was not installed on the way
    }

    [Fact]
    public async Task SecondStart_DoesNothing()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        Bundle(dir, PackageBuilder.Default());
        await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        var again = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Empty(again.Installed);
        Assert.Equal(1, again.Skipped);
    }

    [Fact]
    public async Task AppUpdate_BringsANewerVersion_AndKeepsTheOldOneForRollBack()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Loose(dir, PackageBuilder.Default(version: "0.1.0")));
        Bundle(dir, PackageBuilder.Default(version: "0.2.0"));

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Single(result.Installed);
        Assert.Equal("0.2.0", store.Get("test.fake")!.Version.ToString());
        Assert.Equal("0.1.0", store.Get("test.fake")!.PreviousVersion);
    }

    [Fact]
    public async Task RolledBack_IsNotUndoneOnTheNextStart()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Loose(dir, PackageBuilder.Default(version: "0.1.0")));
        Bundle(dir, PackageBuilder.Default(version: "0.2.0"));
        await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));
        await store.RollbackAsync("test.fake"); // the technician went back to 0.1.0

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Empty(result.Installed);
        Assert.Equal("0.1.0", store.Get("test.fake")!.Version.ToString());
    }

    [Fact]
    public async Task Removed_IsNeverAddedBack_EvenByANewerBundle()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Loose(dir, PackageBuilder.Default(version: "0.1.0")));
        await store.RemoveAsync("test.fake");
        Bundle(dir, PackageBuilder.Default(version: "0.3.0"));

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Empty(result.Installed);
        Assert.Null(store.Get("test.fake"));
    }

    [Fact]
    public async Task OlderBundle_DoesNotDowngradeAPackageInstalledByHand()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        await store.InstallAsync(Loose(dir, PackageBuilder.Default(version: "0.5.0")));
        Bundle(dir, PackageBuilder.Default(version: "0.2.0"));

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Empty(result.Installed);
        Assert.Equal("0.5.0", store.Get("test.fake")!.Version.ToString());
    }

    [Fact]
    public async Task BadFiles_AreReported_GoodOnesStillInstall_NothingThrows()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);
        var tampered = PackageBuilder.Default("test.tampered");
        tampered.TamperAfterHash["dtcs.json"] = Encoding.UTF8.GetBytes("[]");
        Bundle(dir, tampered);
        Bundle(dir, PackageBuilder.Default("test.good"));
        File.WriteAllText(Path.Combine(dir.File("bundled"), "junk.gseoem"), "not a zip");

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("bundled"));

        Assert.Equal("test.good", Assert.Single(result.Installed).PackageId);
        Assert.Equal(2, result.Problems.Count);
        Assert.Contains(result.Problems, p => p.SourcePath.EndsWith("junk.gseoem"));
        Assert.Contains(result.Problems, p => p.SourcePath.EndsWith("test.tampered-0.1.0.gseoem"));
        Assert.Null(store.Get("test.tampered"));
    }

    [Fact]
    public async Task MissingFolder_IsNotAnError()
    {
        using var dir = new TempDir();
        var store = NewStore(dir);

        var result = await OemBundledPackageSync.SyncAsync(store, dir.File("no-such-folder"));

        Assert.Same(OemBundledSyncResult.Empty, result);
    }

    [Theory]
    [InlineData(null, false, "0.1.0", true)]            // never had it
    [InlineData("0.1.0", true, "0.2.0", true)]          // newer than the one in use
    [InlineData("0.2.0", true, "0.2.0", false)]         // same version
    [InlineData("0.3.0", true, "0.2.0", false)]         // older
    [InlineData("0.1.0", false, "0.2.0", false)]        // removed by the technician
    public void ShouldInstall_Rules(string? knownVersion, bool knownActive, string bundledVersion, bool expected)
    {
        var known = knownVersion is null
            ? Array.Empty<OemPackageInfo>()
            : new[] { new OemPackageInfo { Id = "p", Version = SemanticVersion.Parse(knownVersion), IsActive = knownActive } };
        var bundled = new OemPackageManifest { Id = "p", Version = SemanticVersion.Parse(bundledVersion) };

        Assert.Equal(expected, OemBundledPackageSync.ShouldInstall(bundled, known));
    }

    [Fact]
    public void ShouldInstall_ActiveOlderThanTheKeptVersion_IsNotUpgradedToThatKeptVersion()
    {
        var known = new[]
        {
            new OemPackageInfo { Id = "p", Version = SemanticVersion.Parse("0.1.0"), IsActive = true },
            new OemPackageInfo { Id = "p", Version = SemanticVersion.Parse("0.2.0"), IsActive = false },
        };

        Assert.False(OemBundledPackageSync.ShouldInstall(new OemPackageManifest { Id = "p", Version = SemanticVersion.Parse("0.2.0") }, known));
        Assert.True(OemBundledPackageSync.ShouldInstall(new OemPackageManifest { Id = "p", Version = SemanticVersion.Parse("0.3.0") }, known));
    }
}
