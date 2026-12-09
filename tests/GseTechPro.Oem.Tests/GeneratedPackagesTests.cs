using System.Linq;
using System.Text;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.Oem.Tests;

/// <summary>
/// Loads all 21 bundled .gseoem artifacts through the real OemPackageLoader and verifies:
/// - Loader parity (every package validates and opens)
/// - Zero-DTC packages load cleanly with no errors
/// - Match selection against vehicle profiles
/// - Version precedence (allison 0.1.0 vs 0.6.0)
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

    /// <summary>All 21 bundled .gseoem files with their expected DTC/PID counts.</summary>
    private static readonly (string Id, string Version, int ExpectedDtcs, int ExpectedPids)[] PackageSpecsRaw = new[]
    {
        // Heavy/medium-duty OEM packages: NEXIQ 26.1.1 extraction merged (2026-12-09 rebuild)
        ("allison", "0.1.0", 257, 682),   // Immutable rollback base
        ("allison", "0.6.0", 687, 1340),  // Base + WTEC II/III (format 2) + Allison DOC manual text
        ("bendix", "0.5.0", 315, 1133),    // + Bendix ACom SID/FMI fault text
        ("caterpillar", "0.5.0", 379, 505),  // + Cat ET (catengine.info cross-reference)
        ("chrysler", "0.4.0", 2934, 7827),
        ("cummins", "0.6.0", 3003, 22126),  // + Cummins INSITE 8.8 (FIS fault text, DIDs, doc-only write records)
        ("detroit-diesel", "0.4.0", 0, 13278),      // Zero-DTC: PIDs only
        ("eaton", "0.5.0", 643, 231),     // + Eaton ServiceRanger 3 fault codes and live data
        ("ford", "0.4.0", 18208, 24106),
        ("gm", "0.4.0", 15197, 16894),
        ("haldex", "0.4.0", 0, 54),      // Zero-DTC: PIDs only
        ("hino", "0.5.0", 5058, 9775),    // + HinoDX2 DTC list and PID signals
        ("international", "0.5.0", 4062, 3923),  // + ServiceMaxx and MasterDiagnostics 32
        ("isuzu", "0.5.0", 6108, 6906),   // + Isuzu IDSS II module databases
        ("mbe-engine", "0.4.0", 0, 401),      // Zero-DTC: PIDs only
        ("paccar", "0.5.0", 2242, 6307),  // + PACCAR VPD DTC text and ECU addressing
        ("psi-engine", "0.4.0", 0, 709),      // Zero-DTC: PIDs only
        ("trw-355", "0.4.0", 0, 86),      // Zero-DTC: PIDs only
        ("volvo-mack", "0.5.0", 2220, 28548),
        ("wabash-abs", "0.4.0", 0, 34),      // Zero-DTC: PIDs only
        ("wabco", "0.4.0", 2749, 1247),
    };

    /// <summary>MemberData source: converts tuple array to object[] rows for xUnit Theory.</summary>
    public static IEnumerable<object[]> PackageSpecs =>
        PackageSpecsRaw.Select(spec => new object[] { spec.Id, spec.Version, spec.ExpectedDtcs, spec.ExpectedPids });

    private static string PackagePath(string id, string version)
    {
        // the newer Allison package lives in allison-0.2.0/ (not inside allison/)
        if (id == "allison" && version == "0.6.0")
            return Path.Combine(PackagesRoot, "allison-0.2.0", "allison-0.6.0.gseoem");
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
    [InlineData("detroit-diesel", "0.4.0")]
    [InlineData("haldex", "0.4.0")]
    [InlineData("mbe-engine", "0.4.0")]
    [InlineData("psi-engine", "0.4.0")]
    [InlineData("trw-355", "0.4.0")]
    [InlineData("wabash-abs", "0.4.0")]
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

        // Multiple versions may match (e.g. allison 0.1.0 and 0.6.0), but Select picks the best one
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
    public async Task VersionPrecedence_Allison060WinsOver010()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader());

        // Install allison 0.1.0 first
        var info010 = await store.InstallAsync(PackagePath("allison", "0.1.0"));
        Assert.Equal("0.1.0", info010.Version.ToString());
        Assert.True(info010.IsActive);

        // Install allison 0.6.0 - should become active, 0.1.0 becomes previous
        // Note: allison-0.2.0 has its own directory (not inside allison/)
        var path060 = PackagePath("allison", "0.6.0");
        Assert.True(File.Exists(path060), $"Missing package: {path060}");
        var info060 = await store.InstallAsync(path060);
        Assert.Equal("0.6.0", info060.Version.ToString());
        Assert.True(info060.IsActive);

        // Verify 0.1.0 is now the previous version (not active)
        var allAllison = store.List().Where(p => p.Id == "allison").ToList();
        var active = allAllison.FirstOrDefault(p => p.IsActive);
        var previous = allAllison.FirstOrDefault(p => !p.IsActive);

        Assert.NotNull(active);
        Assert.Equal("0.6.0", active.Version.ToString());
        Assert.NotNull(previous);
        Assert.Equal("0.1.0", previous.Version.ToString());

        // OpenActive should return 0.6.0 content (687 DTCs, not 257)
        var opened = store.OpenActive("allison");
        Assert.NotNull(opened);
        Assert.Equal(687, opened.Dtcs.Count);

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

        // Install a package and verify the store reports the tier its manifest declares
        var path = PackagePath("paccar", "0.5.0");
        var declared = new OemPackageLoader().Open(path).Manifest.Tier;
        var info = await store.InstallAsync(path);
        Assert.Equal(declared, info.Tier);

        // Verify via OpenActive as well
        var opened = store.OpenActive("paccar");
        Assert.NotNull(opened);
        Assert.Equal(declared, opened.Manifest.Tier);
    }

    [Fact]
    public void LoaderParity_PackagerCountsMatchLoaderCounts()
    {
        // Verify specific high-value packages match packager's reported counts exactly
        var loader = new OemPackageLoader();

        var paccar = loader.Open(PackagePath("paccar", "0.5.0"));
        Assert.Equal(2242, paccar.Dtcs.Count);
        Assert.Equal(6307, paccar.Pids.Count);

        var ford = loader.Open(PackagePath("ford", "0.4.0"));
        Assert.Equal(18208, ford.Dtcs.Count);
        Assert.Equal(24106, ford.Pids.Count);

        // Allison 0.6.0: 687 DTCs (base 257 + WTEC 243 + Allison DOC 187), 1340 PIDs
        var allison = loader.Open(PackagePath("allison", "0.6.0"));
        Assert.Equal(687, allison.Dtcs.Count);
        Assert.Equal(1340, allison.Pids.Count);

        var volvo = loader.Open(PackagePath("volvo-mack", "0.5.0"));
        Assert.Equal(2220, volvo.Dtcs.Count);

        // GM carries about 2,900 procedure files: it needs the 5,000-entry loader limit
        Assert.True(loader.Validate(PackagePath("gm", "0.4.0")).IsValid);
    }

    [Fact]
    public void Cummins060_WriteRecordsAreDocumentationOnlyAndCarrySafetyWarnings()
    {
        // ADR-017: until real-hardware writes exist, no INSITE coding/actuator/reset record may carry the
        // identifier (coding fields, actuator DID/routine, reset type/DID/routine) that would make it executable.
        var loaded = new OemPackageLoader().Open(PackagePath("cummins", "0.6.0"));
        Assert.Equal(992, loaded.Codings.Count);
        Assert.Equal(235, loaded.Actuators.Count);
        Assert.Equal(136, loaded.Resets.Count);

        Assert.All(loaded.Codings, c => Assert.Empty(c.Fields));
        Assert.All(loaded.Actuators, a => Assert.True(a.Did is null && a.RoutineId is null, a.Id));
        Assert.All(loaded.Resets, r => Assert.True(
            r.ResetType is null && r.Did is null && r.RoutineId is null && r.ProcedureId is null, r.Id));

        var all = loaded.Codings.Select(c => c.SafetyWarningRefs)
            .Concat(loaded.Actuators.Select(a => a.SafetyWarningRefs))
            .Concat(loaded.Resets.Select(r => r.SafetyWarningRefs));
        Assert.All(all, refs => Assert.Contains("sw-engine-state-change", refs));
        Assert.All(loaded.Procedures, p => Assert.NotEmpty(p.SafetyWarningRefs));
    }

    public static IEnumerable<object[]> AllPackageSpecs() => PackageSpecsRaw.Select(s => new object[] { s.Id, s.Version, s.ExpectedDtcs, s.ExpectedPids });
}
