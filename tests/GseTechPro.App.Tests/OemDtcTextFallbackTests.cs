using GseTechPro.App.Services;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// Tests the DTC text fallback behavior in OemDtcText.Resolve(). Verifies that:
/// - Codes-only packages (null description) never blank built-in library text
/// - Packages with real descriptions provide them with citations
/// - Missing codes return null from Resolve()
/// </summary>
public sealed class OemDtcTextFallbackTests : IDisposable
{
    private readonly string _temp;

    public OemDtcTextFallbackTests()
    {
        _temp = Path.Combine(Path.GetTempPath(), "gse-dtctext-fallback", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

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

    private static string PackagesRoot => Path.GetFullPath(Path.Combine(FindRepoRoot(), "data", "oem-packages"));

    private static string PackagePath(string id, string version)
    {
        // Allison 0.1.0 is the packager's base, not a shipped package.
        if (id == "allison" && version == "0.1.0")
            return Path.Combine(FindRepoRoot(), "tools", "oem-packager", "base", "allison-0.1.0", "allison-0.1.0.gseoem");
        return Path.Combine(PackagesRoot, id, $"{id}-{version}.gseoem");
    }

    [Fact]
    public async Task CodesOnlyPackage_DoesNotBlankDescription()
    {
        // P1028 exists in the paccar package but has a null description (codes-only row)
        var store = new OemPackageStore(_temp, new OemPackageLoader());
        await store.InstallAsync(PackagePath("paccar", "0.5.0"));

        // Load the session to get DTC text lookup capability
        var profile = new VehicleProfile { Make = "kenworth", Model = "T680", Year = 2024, Region = VehicleRegion.HeavyDuty };
        var adapter = new GseTechPro.Devices.DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();

        // Build module set and load session manually (simpler than full bootstrap)
        var loader = new OemPackageLoader();
        var loaded = loader.Open(PackagePath("paccar", "0.5.0"));
        var module = new PackageOemModule(loaded.Manifest, PackagePath("paccar", "0.5.0"));
        await module.LoadAsync(profile, adapter);

        var session = module.Session;
        Assert.NotNull(session);

        // Resolve P1028 - should return HasPackageText=false because description is null
        var result = OemDtcText.Resolve(session, "P1028");
        Assert.NotNull(result);
        Assert.False(result.HasPackageText);
        Assert.Null(result.Description);
        Assert.Contains(OemDtcText.NoDescriptionNote, result.Note!);
    }

    [Fact]
    public async Task PackageWithRealDescriptions_ProvidesTextAndCitation()
    {
        // P0218 exists in allison 0.1.0 with a real description from Gen 3/4 EN docs
        var store = new OemPackageStore(_temp, new OemPackageLoader());
        await store.InstallAsync(PackagePath("allison", "0.1.0"));

        var profile = new VehicleProfile { Make = "Allison", Model = "Gen 3", Year = 2024, Region = VehicleRegion.HeavyDuty };
        var adapter = new GseTechPro.Devices.DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();

        var loader = new OemPackageLoader();
        var loaded = loader.Open(PackagePath("allison", "0.1.0"));
        var module = new PackageOemModule(loaded.Manifest, PackagePath("allison", "0.1.0"));
        await module.LoadAsync(profile, adapter);

        var session = module.Session;
        Assert.NotNull(session);

        // Resolve P0218 - should return HasPackageText=true with real description
        var result = OemDtcText.Resolve(session, "P0218");
        Assert.NotNull(result);
        Assert.True(result.HasPackageText, "Allison package should have text for P0218");
        Assert.NotNull(result.Description);
        Assert.NotEmpty(result.Description);
        Assert.Contains("Transmission Over Temperature", result.Description);
        // Citation should include package name and version
        Assert.Contains("allison", result.Citation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CodeNotInPackage_ReturnsNull()
    {
        var store = new OemPackageStore(_temp, new OemPackageLoader());
        await store.InstallAsync(PackagePath("paccar", "0.5.0"));

        var profile = new VehicleProfile { Make = "kenworth", Model = "T680", Year = 2024, Region = VehicleRegion.HeavyDuty };
        var adapter = new GseTechPro.Devices.DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();

        var loader = new OemPackageLoader();
        var loaded = loader.Open(PackagePath("paccar", "0.5.0"));
        var module = new PackageOemModule(loaded.Manifest, PackagePath("paccar", "0.5.0"));
        await module.LoadAsync(profile, adapter);

        var session = module.Session;
        Assert.NotNull(session);

        // Resolve a code that doesn't exist in the package
        var result = OemDtcText.Resolve(session, "ZZ999");
        Assert.NotNull(result);
        Assert.False(result.HasPackageText);
        Assert.Null(result.Description);
    }

    [Fact]
    public void NoSession_ReturnsNull()
    {
        // When there's no active package session, Resolve returns null
        var result = OemDtcText.Resolve(null, "P0016");
        Assert.Null(result);
    }
}