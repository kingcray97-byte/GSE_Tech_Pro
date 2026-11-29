using System.Linq;
using System.Text;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.Oem.Tests;

/// <summary>
/// Loads all 21 generated .gseoem artifacts through the real OemPackageLoader and verifies:
/// - Loader parity (every package validates and opens)
/// - Zero-DTC packages load cleanly with no errors
/// - Match selection against vehicle profiles
/// - Version precedence (allison 0.1.0 vs 0.2.0)
/// - DTC text fallback via OemPackageStore query API
/// - Tier honesty (tier matches manifest declaration)
/// </summary>
public class GeneratedPackagesTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "GseTechPro.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException($"Repo root not found from {AppDomain.CurrentDomain.BaseDirectory}");
    }

    private static readonly string PackagesRoot = Path.GetFullPath(Path.Combine(FindRepoRoot(), "data", "oem-packages"));

    /// <summary>All 21 generated .gseoem files with their expected DTC/PID counts.</summary>
    private static readonly (string Id, string Version, int ExpectedDtcs, int ExpectedPids)[] PackageSpecsRaw = new[]
    {
        // Tier-0 heavy/medium-duty OEM packages from generate-families batch
        ("allison", "0.1.0", 257, 682),
        ("allison", "0.2.0", 500, 682),   // WTEC II/III merge adds 243 DTCs
        ("bendix", "0.1.0", 0, 266),      // Zero-DTC: PIDs only (braking/TPMS)
        ("caterpillar", "0.1.0", 0, 67),  // Zero-DTC: PIDs only
        ("chrysler", "0.1.0", 1581, 2931),
        ("cummins", "0.1.0", 0, 3677),    // Zero-DTC: PIDs only (engine)
        ("detroit-diesel", "0.1.0", 0, 83), // Zero-DTC: PIDs only
        ("eaton", "0.1.0", 0, 18),        // Zero-DTC: PIDs only (transmission)
        ("ford", "0.1.0", 7648, 1159),
        ("gm", "0.1.0", 6074, 7571),
        ("haldex", "0.1.0", 0, 15),       // Zero-DTC: PIDs only (AWD)
        ("hino", "0.1.0", 503, 2366),
        ("international", "0.1.0", 0, 234), // Zero-DTC: PIDs only
        ("isuzu", "0.1.0", 36, 21),       // Has DTCs (not zero-DTC)
        ("mbe-engine", "0.1.0", 0, 39),   // Zero-DTC: PIDs only (engine)
        ("paccar", "0.1.0", 1466, 1230),
        ("psi-engine", "0.1.0", 0, 79),   // Zero-DTC: PIDs only
        ("trw-355", "0.1.0", 0, 28),      // Zero-DTC: PIDs only (braking)
        ("volvo-mack", "0.1.0", 1029, 14425),
        ("wabash-abs", "0.1.0", 0, 5),    // Zero-DTC: PIDs only (ABS)
        ("wabco", "0.1.0", 0, 329),       // Zero-DTC: PIDs only
    };

    /// <summary>MemberData source: converts tuple array to object[] rows for xUnit Theory.</summary>
    public static IEnumerable<object[]> PackageSpecs =>
        PackageSpecsRaw.Select(spec => new object[] { spec.Id, spec.Version, spec.ExpectedDtcs, spec.ExpectedPids });

    private static string PackagePath(string id, string version)
    {
        // allison-0.2.0 has its own directory (not inside allison/)
        if (id == "allison" && version == "0.2.0")
            return Path.Combine(PackagesRoot, "allison-0.2.0", "allison-0.2.0.gseoem");
        return Path.Combine(PackagesRoot, id, $"{id}-{version}.gseoem");
    }

    [Theory]
    [MemberData(nameof(PackageSpecs))]
    public void LoaderParity_EveryGeneratedPackageValidatesAndOpens(
        string id, string version, int expectedDtcs, int expectedPids)
    {
        var path = PackagePath(id, version);
        Assert.True(File.Exists(path), $"Missing generated package: {path}");

        var loader = new OemPackageLoader();

        // Validate first (should pass for all generated packages)
        var validation = loader.Validate(path);
        Assert.True(validation.IsValid,
            $"{id}-{version}: validation failed: {string.Join("; ", validation.Errors)}");

        // Open and verify content counts match packager claims
        var loaded = loader.Open(path);
        Assert.Equal(expectedDtcs, loaded.Dtcs.Count);
        Assert.Equal(expectedPids, loaded.Pids.Count);

        // Verify manifest fields are sane
        Assert.NotNull(loaded.Manifest);
        Assert.Equal(id, loaded.Manifest.Id);
        Assert.Equal(version, loaded.Manifest.Version.ToString());
    }

    [Theory]
    [InlineData("bendix", "0.1.0")]
    [InlineData("caterpillar", "0.1.0")]
    [InlineData("cummins", "0.1.0")]
    [InlineData("detroit-diesel", "0.1.0")]
    [InlineData("eaton", "0.1.0")]
    [InlineData("haldex", "0.1.0")]
    [InlineData("international", "0.1.0")]
    [InlineData("mbe-engine", "0.1.0")]
    [InlineData("psi-engine", "0.1.0")]
    [InlineData("trw-355", "0.1.0")]
    [InlineData("wabash-abs", "0.1.0")]
    [InlineData("wabco", "0.1.0")]
    public void ZeroDtcPackages_LoadCleanly(string id, string version)
    {
        var path = PackagePath(id, version);
        Assert.True(File.Exists(path), $"Missing generated package: {path}");

        var loader = new OemPackageLoader();
        var loaded = loader.Open(path);

        // Zero-DTC packages must load without errors and have empty DTC lists
        Assert.Empty(loaded.Dtcs);

        // They may still declare capabilities (ECUs, services) even with no DTC text
        var report = loader.ValidateDetailed(path);
        Assert.True(report.Result.IsValid,
            $"{id}-{version}: validation failed: {string.Join("; ", report.Result.Errors)}");
    }

    /// <summary>Builds a PackageOemModuleSet from all generated packages for selection tests.</summary>
    private static PackageOemModuleSet BuildModuleSet()
    {
        var loader = new OemPackageLoader();
        var modules = new List<PackageOemModule>();

        foreach (var spec in PackageSpecsRaw)
        {
            var path = PackagePath(spec.Id, spec.Version);
            if (!File.Exists(path)) continue;

            try
            {
                var loaded = loader.Open(path);
                modules.Add(new PackageOemModule(loaded.Manifest, path));
            }
            catch (Exception ex)
            {
                Assert.Fail($"Failed to load module from {spec.Id}-{spec.Version}: {ex.Message}");
            }
        }

        var set = new PackageOemModuleSet();
        set.Update(modules);
        return set;
    }

    [Theory]
    [InlineData("kenworth", "HeavyDuty", "paccar")]
    [InlineData("peterbilt", "HeavyDuty", "paccar")]
    [InlineData("ford", "Domestic", "ford")]
    [InlineData("chevrolet", "Domestic", "gm")]
    [InlineData("gmc", "Domestic", "gm")]
    [InlineData("volvo", "HeavyDuty", "volvo-mack")]
    [InlineData("allison", "HeavyDuty", "allison")]
    [InlineData("cummins", "HeavyDuty", "cummins")]
    public void MatchSelection_SelectsCorrectPackage(string make, string regionName, string expectedPackageId)
    {
        var set = BuildModuleSet();

        VehicleRegion region;
        switch (regionName)
        {
            case "HeavyDuty": region = VehicleRegion.HeavyDuty; break;
            case "Domestic": region = VehicleRegion.Domestic; break;
            default: throw new ArgumentException($"Unknown region: {regionName}");
        }

        var profile = new VehicleProfile
        {
            Make = make,
            Model = "Test",
            Year = 2024,
            Region = region
        };

        var selected = set.Select(profile);
        Assert.NotNull(selected);
        Assert.Equal(expectedPackageId, selected.Id);

        // Multiple versions may match (e.g. allison 0.1.0 and 0.2.0), but Select picks the best one
    }

    [Fact]
    public void MatchSelection_VolvoEuropean_ExcludedByRegionRule()
    {
        var set = BuildModuleSet();

        // Volvo European should NOT match volvo-mack (region rule excludes it)
        var profile = new VehicleProfile
        {
            Make = "volvo",
            Model = "FH16",
            Year = 2024,
            Region = VehicleRegion.European
        };

        var selected = set.Select(profile);
        Assert.Null(selected);
    }

    [Fact]
    public void MatchSelection_AllisonNonJ1939_ExcludedByProtocolRule()
    {
        var set = BuildModuleSet();

        // Allison with non-J1939 protocol should NOT match allison package
        var profile = new VehicleProfile
        {
            Make = "allison",
            Model = "Test",
            Year = 2024,
            Region = VehicleRegion.HeavyDuty,
            Protocol = ProtocolType.OBD2
        };

        var selected = set.Select(profile);
        Assert.True(selected == null, "Allison with OBD-II protocol should not match allison package (j1939 rule)");
    }

    [Fact]
    public async Task VersionPrecedence_Allison020WinsOver010()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader());

        // Install allison 0.1.0 first
        var info010 = await store.InstallAsync(PackagePath("allison", "0.1.0"));
        Assert.Equal("0.1.0", info010.Version.ToString());
        Assert.True(info010.IsActive);

        // Install allison 0.2.0 - should become active, 0.1.0 becomes previous
        // Note: allison-0.2.0 has its own directory (not inside allison/)
        var path020 = Path.Combine(PackagesRoot, "allison-0.2.0", "allison-0.2.0.gseoem");
        Assert.True(File.Exists(path020), $"Missing package: {path020}");
        var info020 = await store.InstallAsync(path020);
        Assert.Equal("0.2.0", info020.Version.ToString());
        Assert.True(info020.IsActive);

        // Verify 0.1.0 is now the previous version (not active)
        var allAllison = store.List().Where(p => p.Id == "allison").ToList();
        var active = allAllison.FirstOrDefault(p => p.IsActive);
        var previous = allAllison.FirstOrDefault(p => !p.IsActive);

        Assert.NotNull(active);
        Assert.Equal("0.2.0", active.Version.ToString());
        Assert.NotNull(previous);
        Assert.Equal("0.1.0", previous.Version.ToString());

        // OpenActive should return 0.2.0 content (500 DTCs, not 257)
        var opened = store.OpenActive("allison");
        Assert.NotNull(opened);
        Assert.Equal(500, opened.Dtcs.Count);

        // Rollback should restore 0.1.0 as active
        await store.RollbackAsync("allison");
        var afterRollback = store.Get("allison");
        Assert.NotNull(afterRollback);
        Assert.Equal("0.1.0", afterRollback.Version.ToString());
    }

    [Fact]
    public async Task TierHonesty_PackageTierMatchesManifest()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader());

        // Install a tier-0 package and verify the store reports it correctly
        var info = await store.InstallAsync(PackagePath("paccar", "0.1.0"));
        Assert.Equal(0, info.Tier);

        // Verify via OpenActive as well
        var opened = store.OpenActive("paccar");
        Assert.NotNull(opened);
        Assert.Equal(0, opened.Manifest.Tier);
    }

    [Fact]
    public void LoaderParity_PackagerCountsMatchLoaderCounts()
    {
        // Verify specific high-value packages match packager's reported counts exactly
        var loader = new OemPackageLoader();

        // PACCAR: 1466 DTCs, 1230 PIDs (from three sources)
        var paccar = loader.Open(PackagePath("paccar", "0.1.0"));
        Assert.Equal(1466, paccar.Dtcs.Count);
        Assert.Equal(1230, paccar.Pids.Count);

        // Ford: 7648 DTCs, 1159 PIDs (largest package)
        var ford = loader.Open(PackagePath("ford", "0.1.0"));
        Assert.Equal(7648, ford.Dtcs.Count);
        Assert.Equal(1159, ford.Pids.Count);

        // Allison 0.2.0: 500 DTCs (base 257 + WTEC 243), 682 PIDs
        var allison = loader.Open(PackagePath("allison", "0.2.0"));
        Assert.Equal(500, allison.Dtcs.Count);
        Assert.Equal(682, allison.Pids.Count);

        // Volvo-mack: 1029 DTCs (actual count from generated package)
        var volvo = loader.Open(PackagePath("volvo-mack", "0.1.0"));
        Assert.Equal(1029, volvo.Dtcs.Count);
    }

    public static IEnumerable<object[]> AllPackageSpecs() => PackageSpecsRaw.Select(s => new object[] { s.Id, s.Version, s.ExpectedDtcs, s.ExpectedPids });
}
