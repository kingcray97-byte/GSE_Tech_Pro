using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GseTechPro.App.Services;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Data;
using GseTechPro.Devices;
using GseTechPro.Oem;
using Microsoft.UI.Xaml;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// Setup › OEM Packages (the package manager): the install check (what installing each file would do), details of a
/// package, code search, and the page's install / downgrade / remove flows. All packages here are obviously fake.
/// </summary>
public sealed class OemPackageManagerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "gse-app-oem-manager-tests", Guid.NewGuid().ToString("N"));

    public OemPackageManagerTests() => Directory.CreateDirectory(_temp);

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

    // ---------- fixtures ----------

    private sealed class EmptyCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<VehicleYear> GetYears() => Array.Empty<VehicleYear>();
        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) => Array.Empty<VehicleMake>();
        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null) =>
            Array.Empty<VehicleModel>();
    }

    private static OemPackageManifest Manifest(string id, string version, int tier = 1, OemMatchRules? match = null) => new()
    {
        Id = id,
        Name = "Fake " + id,
        Version = SemanticVersion.Parse(version),
        EngineApiMin = SemanticVersion.Parse("1.0.0"),
        EngineApiMax = SemanticVersion.Parse("1.9.0"),
        Tier = tier,
        Match = match ?? new OemMatchRules { Makes = new[] { "FakeMake" } },
    };

    private static OemPackageInfo Info(string id, string version, bool active = true, string? previous = null) => new()
    {
        Id = id,
        Name = "Fake " + id,
        Version = SemanticVersion.Parse(version),
        IsActive = active,
        PreviousVersion = previous,
        InstallPath = Path.Combine("C:\\fake", id, version),
    };

    private static OemValidationReport Valid(OemPackageManifest manifest, params string[] warnings) =>
        new(new OemPackageValidationResult { IsValid = true, Manifest = manifest }, warnings);

    private static OemValidationReport Invalid(params string[] errors) =>
        new(new OemPackageValidationResult { IsValid = false, Errors = errors }, Array.Empty<string>());

    private static IReadOnlyList<OemDtc> ManyDtcs(int count) => Enumerable.Range(1, count)
        .Select(i => new OemDtc { DisplayCode = $"FAKE-{i:0000}", Description = i % 2 == 0 ? $"Fake pressure fault {i}" : null })
        .ToList();

    /// <summary>Builds a fake `.gseoem` in <paramref name="folder"/>. <paramref name="tamper"/> breaks a hash.</summary>
    private string BuildPackage(string version = "0.1.0", bool tamper = false, string id = "test.fake", string? folder = null)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["ecus.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { new OemEcu { Id = "ecu-a", Name = "Fake ECU A" } })),
            ["dtcs.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemDtc { DisplayCode = "FAKE-0001", Description = "Fake hydraulic pressure low", System = "transmission" },
                new OemDtc { DisplayCode = "FAKE-0003", Description = "  " },
            })),
            ["pids.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemPid { Id = "fake_pid_1", Name = "Fake output speed", Unit = "rpm", Scale = 0.5, Offset = 0 },
            })),
            ["vehicles.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemVehicleEntry { Year = 2020, Make = "FakeMake", Model = "FakeModel", Region = VehicleRegion.HeavyDuty },
            })),
        };

        var manifest = Manifest(id, version) with
        {
            Capabilities = new[] { "read_dtc" },
            Files = files.Select(f => new OemFileEntry
            {
                Path = f.Key,
                Sha256 = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(),
                SizeBytes = f.Value.Length,
            }).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
            Source = "Fake test data (not a real manual)",
            CoverageNote = "TODO: needs spec from manual",
        };

        var dir = folder ?? _temp;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{id}-{version}{(tamper ? "-bad" : "")}.gseoem");
        using (var stream = new FileStream(path, FileMode.Create))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(zip, "manifest.json", Encoding.UTF8.GetBytes(OemPackageJson.SerializeManifest(manifest)));
            foreach (var (name, data) in files)
                Write(zip, name, tamper && name == "dtcs.json" ? Encoding.UTF8.GetBytes("[]") : data);
        }

        return path;
    }

    private static void Write(ZipArchive zip, string name, byte[] data)
    {
        using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        s.Write(data, 0, data.Length);
    }

    private OemPackageServices Services() =>
        OemPackageServices.Bootstrap(new OemModuleRegistry(), new EmptyCatalog(), Path.Combine(_temp, "oem"));

    private static async Task<MainShellViewModel> CreateViewModelAsync(OemPackageServices? services)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"gse-oemmgr-{Guid.NewGuid():N}.db");
        var data = new DataServices(new DatabaseOptions { DatabasePath = dbPath });
        await data.InitializeAsync();
        return new MainShellViewModel(data, new DiagnosticAdapterFactory(), oemPackages: services);
    }

    // ---------- install planner (pure) ----------

    [Fact]
    public void Planner_ClassifiesEachFileAgainstInstalledPackages()
    {
        var installed = new[]
        {
            Info("pkg.up", "0.1.0"),
            Info("pkg.same", "0.2.0"),
            Info("pkg.down", "0.3.0"),
            Info("pkg.removed", "0.1.0", active: false),
        };

        var plan = OemInstallPlanner.Plan(new[]
        {
            ("new.gseoem", Valid(Manifest("pkg.new", "1.0.0"))),
            ("up.gseoem", Valid(Manifest("pkg.up", "0.2.0"))),
            ("same.gseoem", Valid(Manifest("pkg.same", "0.2.0"))),
            ("down.gseoem", Valid(Manifest("pkg.down", "0.2.0"))),
            ("removed.gseoem", Valid(Manifest("pkg.removed", "0.2.0"))),
            ("bad.gseoem", Invalid("dtcs.json: SHA-256 does not match the manifest.")),
        }, installed);

        Assert.Equal(
            new[]
            {
                OemInstallAction.New, OemInstallAction.Upgrade, OemInstallAction.AlreadyInstalled,
                OemInstallAction.Downgrade, OemInstallAction.Restore, OemInstallAction.Invalid,
            },
            plan.Select(c => c.Action));
        Assert.Equal(new[] { true, true, false, false, true, false }, plan.Select(c => c.IsSelected));
        Assert.Contains("v0.1.0 is kept for roll back", plan[1].ActionText);
        Assert.Contains("v0.1.0 was removed", plan[4].ActionText);
        Assert.Equal("dtcs.json: SHA-256 does not match the manifest.", Assert.Single(plan[5].Errors));
        Assert.Equal("bad.gseoem", plan[5].Title); // no manifest: the file name is all we know
    }

    [Fact]
    public void Planner_SeveralFilesForOnePackage_OffersOnlyTheNewest()
    {
        var plan = OemInstallPlanner.Plan(new[]
        {
            ("a-0.1.0.gseoem", Valid(Manifest("pkg.a", "0.1.0"))),
            ("a-0.3.0.gseoem", Valid(Manifest("pkg.a", "0.3.0"))),
            ("a-0.3.0-copy.gseoem", Valid(Manifest("pkg.a", "0.3.0"))),
            ("a-0.2.0.gseoem", Valid(Manifest("pkg.a", "0.2.0"))),
        }, Array.Empty<OemPackageInfo>());

        Assert.Equal(
            new[] { OemInstallAction.Superseded, OemInstallAction.New, OemInstallAction.Superseded, OemInstallAction.Superseded },
            plan.Select(c => c.Action));
        Assert.Single(plan, c => c.WillInstall);
    }

    [Fact]
    public void Planner_InvalidWithoutErrors_StillSaysWhy()
    {
        var plan = OemInstallPlanner.Plan(new[] { ("x.gseoem", Invalid()) }, Array.Empty<OemPackageInfo>());

        Assert.Equal("The file is not a valid OEM package.", Assert.Single(plan[0].Errors));
        Assert.False(plan[0].CanSelect);
    }

    [Fact]
    public void Candidate_Downgrade_SelectableOnlyWhileOlderVersionsAreAllowed()
    {
        var candidate = OemInstallPlanner.Plan(
            new[] { ("down.gseoem", Valid(Manifest("pkg", "0.1.0"))) },
            new[] { Info("pkg", "0.2.0") })[0];

        Assert.False(candidate.CanSelect);
        candidate.IsSelected = true;
        Assert.False(candidate.WillInstall);

        candidate.SetAllowDowngrade(true);
        Assert.True(candidate.CanSelect);
        Assert.True(candidate.WillInstall);

        candidate.SetAllowDowngrade(false);
        Assert.False(candidate.IsSelected); // switching the option off unticks it
        Assert.False(candidate.WillInstall);
    }

    [Fact]
    public void Candidate_ListsAtMostFiveProblems()
    {
        var errors = Enumerable.Range(1, 8).Select(i => $"error {i}").ToArray();
        var candidate = OemInstallPlanner.Plan(new[] { ("x.gseoem", Invalid(errors)) }, Array.Empty<OemPackageInfo>())[0];

        Assert.Equal(OemInstallCandidateViewModel.MaxShownProblems + 1, candidate.Errors.Count);
        Assert.Equal("…and 3 more.", candidate.Errors[^1]);
    }

    // ---------- details and search (pure) ----------

    private static OemLoadedPackage Loaded(OemPackageManifest manifest, IReadOnlyList<OemDtc>? dtcs = null, IReadOnlyList<OemPid>? pids = null) => new()
    {
        Manifest = manifest,
        Dtcs = dtcs ?? Array.Empty<OemDtc>(),
        Pids = pids ?? Array.Empty<OemPid>(),
    };

    [Fact]
    public void Details_ShowsWhatThePackageHolds_AndNothingItDoesNot()
    {
        var manifest = Manifest("pkg", "0.2.0", tier: 0, match: new OemMatchRules
        {
            Makes = new[] { "FakeMake", "OtherMake" },
            YearMin = 2010,
            Regions = new[] { VehicleRegion.HeavyDuty },
        });
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "0.2.0", previous: "0.1.0"),
            Loaded(manifest, ManyDtcs(4), new[] { new OemPid { Id = "p1", Name = "Fake speed" } }));

        Assert.Equal("Fake pkg v0.2.0", details.Title);
        Assert.Equal("v0.1.0 is kept for roll back.", details.PreviousText);
        Assert.Equal("FakeMake, OtherMake", details.MakesText);
        Assert.Equal("2010 and later", details.YearsText);
        Assert.Equal("Heavy duty", details.RegionsText);
        Assert.Equal("Any protocol", details.ProtocolsText);
        Assert.False(details.MatchesEveryVehicle);
        Assert.Equal("None declared", details.CapabilitiesText);
        Assert.Equal("Not recorded in the package.", details.SourceText);
        Assert.Equal("The package has no coverage note.", details.CoverageNote);
        Assert.StartsWith("Tier 0:", details.TierText);
        Assert.Equal("Trouble codes: 4 (2 with a description)", details.ContentLines[0]);
        Assert.Equal("Parameters (PIDs): 1 (0 with a unit)", details.ContentLines[1]);
    }

    [Fact]
    public void Details_TierZeroWithoutDescriptions_SaysSo()
    {
        var dtcs = new[] { new OemDtc { DisplayCode = "A1" }, new OemDtc { DisplayCode = "A2", Description = " " } };
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "1.0.0"), Loaded(Manifest("pkg", "1.0.0", tier: 0), dtcs));

        Assert.Equal("Trouble codes: 2 (no descriptions in this package)", details.ContentLines[0]);
        var hit = Assert.Single(details.Search("A1", parameters: false, out _));
        Assert.Equal("No description in this package.", hit.Text);
        Assert.False(hit.HasText);
    }

    [Fact]
    public void Details_EmptyMatchRules_WarnsItMatchesEveryVehicle()
    {
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "1.0.0"),
            Loaded(Manifest("pkg", "1.0.0", match: new OemMatchRules())));

        Assert.True(details.MatchesEveryVehicle);
        Assert.Equal("Any make", details.MakesText);
        Assert.Equal("Any year", details.YearsText);
    }

    [Fact]
    public void Details_RemovedPackage_SaysRollBackRestoresIt()
    {
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "1.0.0", active: false), Loaded(Manifest("pkg", "1.0.0")));

        Assert.False(details.IsActive);
        Assert.Contains("Roll back restores", details.StatusText);
        Assert.False(details.HasPreviousText);
    }

    [Fact]
    public void Search_ExactCodeFirst_AllWordsMustMatch_AndResultsAreCapped()
    {
        var dtcs = ManyDtcs(250).Append(new OemDtc { DisplayCode = "FAKE", Description = "Fake exact code" }).ToList();
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "1.0.0"), Loaded(Manifest("pkg", "1.0.0"), dtcs));

        var hits = details.Search("fake", parameters: false, out var total);
        Assert.Equal(251, total);
        Assert.Equal(OemPackageDetailsViewModel.MaxSearchResults, hits.Count);
        Assert.Equal("FAKE", hits[0].Code);

        var narrowed = details.Search("pressure 12", parameters: false, out total);
        Assert.Equal(new[] { "FAKE-0012", "FAKE-0112", "FAKE-0120", "FAKE-0122", "FAKE-0124", "FAKE-0126", "FAKE-0128", "FAKE-0212" }, narrowed.Select(h => h.Code));
        Assert.Equal(narrowed.Count, total);

        Assert.Empty(details.Search("   ", parameters: false, out total));
        Assert.Equal(0, total);
    }

    [Fact]
    public void Search_Parameters_MatchesIdNameOrUnit_AndShowsUnitHonestly()
    {
        var pids = new[]
        {
            new OemPid { Id = "spd_out", Name = "Output shaft speed", Unit = "rpm" },
            new OemPid { Id = "tmp_oil", Name = "Oil temperature" },
        };
        var details = OemPackageDetailsViewModel.Build(Info("pkg", "1.0.0"), Loaded(Manifest("pkg", "1.0.0"), pids: pids));

        Assert.Equal("Unit: rpm", Assert.Single(details.Search("rpm", parameters: true, out _)).Detail);
        Assert.Equal("No unit in this package", Assert.Single(details.Search("oil temp", parameters: true, out _)).Detail);
        Assert.Empty(details.Search("oil", parameters: false, out _)); // trouble codes mode does not search parameters
    }

    [Fact]
    public void CodeHit_ShowsNumericCodeSystemAndSpnFmi_WhenThePackageHasThem()
    {
        var hit = OemCodeHitViewModel.FromDtc(new OemDtc
        {
            DisplayCode = "P0700", NumericCode = "1792", System = "transmission", Spn = 520, Fmi = 3, Description = "Fake",
        });

        Assert.Equal("Code 1792 · transmission · SPN 520 FMI 3", hit.Detail);
        Assert.Equal("", OemCodeHitViewModel.FromDtc(new OemDtc { DisplayCode = "X", NumericCode = "X" }).Detail);
    }

    // ---------- the page ----------

    [Fact]
    public async Task OpenPage_ShowsPackageManager_UnderSettings_AndSelectsFirstPackage()
    {
        using var services = Services();
        await services.Store!.InstallAsync(BuildPackage());
        var vm = await CreateViewModelAsync(services);

        vm.SelectToolbarAction(MainShellViewModel.OemPackageManagerSectionKey);

        Assert.True(vm.IsOemPackageManagerVisible);
        Assert.Equal(Visibility.Visible, vm.OemPackageManagerVisibility);
        Assert.Equal(Visibility.Collapsed, vm.SettingsViewVisibility);
        Assert.False(vm.IsToolPlaceholderVisible);
        Assert.Equal("Settings", vm.CurrentSidebarSectionKey);
        Assert.Equal(Visibility.Collapsed, vm.DeviceCommandBarVisibility);
        Assert.Equal("test.fake", vm.SelectedOemPackage?.Id);
        Assert.Equal("1 package active.", vm.OemPackagesSummaryText);

        await vm.LoadOemPackageDetailsAsync(vm.SelectedOemPackage);
        var details = Assert.IsType<OemPackageDetailsViewModel>(vm.OemPackageDetails);
        Assert.Equal("Trouble codes: 2 (1 with a description)", details.ContentLines[0]);
        Assert.Equal("TODO: needs spec from manual", details.CoverageNote);
        Assert.Equal("", vm.OemPackageDetailsStatus);

        vm.OemCodeSearchText = "hydraulic";
        vm.SearchOemCodes();
        Assert.Equal("FAKE-0001", Assert.Single(vm.OemCodeHits).Code);
        Assert.Equal("1 trouble code matches.", vm.OemCodeSearchStatus);
    }

    [Fact]
    public async Task CheckFolder_ListsWhatWouldHappen_InstallsNothingUntilInstall()
    {
        using var services = Services();
        var store = services.Store!;
        var vm = await CreateViewModelAsync(services);
        var usb = Path.Combine(_temp, "usb");
        BuildPackage("0.1.0", folder: usb);
        BuildPackage("0.2.0", folder: usb);
        BuildPackage("0.1.0", id: "test.broken", tamper: true, folder: usb);
        File.WriteAllText(Path.Combine(usb, "notes.txt"), "not a package");

        await vm.CheckOemPackageFolderPathAsync(usb);

        Assert.Equal(3, vm.OemInstallCandidates.Count);
        Assert.Empty(store.List());
        var offered = Assert.Single(vm.OemInstallCandidates, c => c.WillInstall);
        Assert.Equal("Fake test.fake v0.2.0", offered.Title);
        Assert.Single(vm.OemInstallCandidates, c => c.Action == OemInstallAction.Superseded);
        Assert.Single(vm.OemInstallCandidates, c => c.Action == OemInstallAction.Invalid && c.HasErrors);
        Assert.Contains("1 package is ready to install.", vm.OemPackagesStatusMessage);
        Assert.Contains("1 file failed the checks", vm.OemPackagesStatusMessage);
        Assert.Equal("Install 1 package", vm.InstallCheckedOemPackagesText);
        Assert.True(vm.CanInstallCheckedOemPackages);

        await vm.InstallCheckedOemPackagesAsync();

        var info = Assert.Single(store.List());
        Assert.Equal("0.2.0", info.Version.ToString());
        Assert.Equal("Installed v0.2.0.", offered.ResultText);
        Assert.Equal("Installed 1 package.", vm.OemPackagesStatusMessage);
        Assert.Equal("test.fake", vm.SelectedOemPackage?.Id);
        Assert.False(vm.CanInstallCheckedOemPackages);
    }

    [Fact]
    public async Task CheckFolder_Empty_SaysSo()
    {
        using var services = Services();
        var vm = await CreateViewModelAsync(services);
        var empty = Path.Combine(_temp, "empty");
        Directory.CreateDirectory(empty);

        await vm.CheckOemPackageFolderPathAsync(empty);

        Assert.Empty(vm.OemInstallCandidates);
        Assert.StartsWith("No .gseoem package files in", vm.OemPackagesStatusMessage);

        await vm.CheckOemPackageFolderPathAsync(Path.Combine(_temp, "missing"));
        Assert.StartsWith("Could not read the folder", vm.OemPackagesStatusMessage);
    }

    [Fact]
    public async Task OlderVersion_InstallsOnlyWithAllowOlderVersions()
    {
        using var services = Services();
        var store = services.Store!;
        var older = BuildPackage("0.1.0");
        await store.InstallAsync(BuildPackage("0.2.0"));
        var vm = await CreateViewModelAsync(services);

        await vm.CheckOemPackagePathsAsync(new[] { older });
        var candidate = Assert.Single(vm.OemInstallCandidates);
        Assert.Equal(OemInstallAction.Downgrade, candidate.Action);
        Assert.Equal(Visibility.Visible, vm.OemDowngradeOptionVisibility);
        Assert.False(vm.CanInstallCheckedOemPackages);

        vm.AllowOemDowngrade = true;
        candidate.IsSelected = true;
        Assert.True(vm.CanInstallCheckedOemPackages);
        await vm.InstallCheckedOemPackagesAsync();

        Assert.Equal("0.1.0", store.Get("test.fake")!.Version.ToString());
        Assert.Equal("0.2.0", store.Get("test.fake")!.PreviousVersion);
    }

    [Fact]
    public async Task Remove_AsksFirst_KeepItLeavesThePackageInUse()
    {
        using var services = Services();
        var store = services.Store!;
        await store.InstallAsync(BuildPackage());
        var vm = await CreateViewModelAsync(services);
        var answers = new Queue<bool>(new[] { false, true });
        var asked = 0;
        vm.ConfirmRemoveOemPackageAsync = _ =>
        {
            asked++;
            return Task.FromResult(answers.Dequeue());
        };
        vm.SelectToolbarAction(MainShellViewModel.OemPackageManagerSectionKey);

        await vm.RemoveSelectedOemPackageAsync();
        Assert.Equal(1, asked);
        Assert.NotNull(store.Get("test.fake"));

        await vm.RemoveSelectedOemPackageAsync();
        Assert.Equal(2, asked);
        Assert.Null(store.Get("test.fake"));

        // The removed package stays listed and selected, its details still load, and Roll back restores it.
        Assert.Equal("Removed", vm.SelectedOemPackage?.StatusText);
        Assert.Equal("0 packages active, 1 removed (can be rolled back).", vm.OemPackagesSummaryText);
        await vm.LoadOemPackageDetailsAsync(vm.SelectedOemPackage);
        Assert.False(vm.OemPackageDetails!.IsActive);

        await vm.RollbackSelectedOemPackageAsync();
        Assert.NotNull(store.Get("test.fake"));
    }

    [Fact]
    public async Task Filter_NarrowsTheList_AndKeepsSelectionWhenStillListed()
    {
        using var services = Services();
        await services.Store!.InstallAsync(BuildPackage(id: "test.alpha"));
        await services.Store!.InstallAsync(BuildPackage(id: "test.beta"));
        var vm = await CreateViewModelAsync(services);
        vm.SelectToolbarAction(MainShellViewModel.OemPackageManagerSectionKey);
        vm.SelectedOemPackage = vm.FilteredOemPackages.Single(r => r.Id == "test.beta");

        vm.OemPackageFilterText = "beta";
        Assert.Equal("test.beta", Assert.Single(vm.FilteredOemPackages).Id);
        Assert.Equal("test.beta", vm.SelectedOemPackage?.Id);

        vm.OemPackageFilterText = "alpha";
        Assert.Equal("test.alpha", Assert.Single(vm.FilteredOemPackages).Id);
        Assert.Null(vm.SelectedOemPackage);

        vm.OemPackageFilterText = "";
        Assert.Equal(2, vm.FilteredOemPackages.Count);
    }

    [Fact]
    public async Task Details_DamagedPackageFiles_SaysSo_DoesNotThrow()
    {
        using var services = Services();
        var info = await services.Store!.InstallAsync(BuildPackage());
        File.WriteAllText(Path.Combine(info.InstallPath, "dtcs.json"), "[]"); // breaks its hash
        var vm = await CreateViewModelAsync(services);
        vm.SelectToolbarAction(MainShellViewModel.OemPackageManagerSectionKey);

        await vm.LoadOemPackageDetailsAsync(vm.SelectedOemPackage);

        Assert.Null(vm.OemPackageDetails);
        Assert.StartsWith("This package's files did not pass their checks", vm.OemPackageDetailsStatus);
    }

    [Fact]
    public async Task StartupSync_InstallsPackagesThatShipWithTheApp_AndSaysSo()
    {
        using var services = Services();
        var bundled = Path.Combine(_temp, "app", "oem-packages");
        BuildPackage("0.1.0", folder: bundled);
        BuildPackage("0.1.0", id: "test.broken", tamper: true, folder: bundled);
        services.BundledPackagesPath = bundled;
        var vm = await CreateViewModelAsync(services);

        var result = await vm.SyncBundledOemPackagesAsync();

        Assert.Equal("test.fake", Assert.Single(result.Installed).PackageId);
        Assert.Single(result.Problems);
        Assert.Equal("test.fake", Assert.Single(vm.InstalledOemPackages).Id);
        Assert.StartsWith("Installed 1 OEM package that came with this version.", vm.OemPackagesStatusMessage);
        Assert.Contains("1 bundled package file could not be installed", vm.OemPackagesStatusMessage);

        // Next start: nothing new is installed; only the bad file is still reported.
        var again = await vm.SyncBundledOemPackagesAsync();
        Assert.Empty(again.Installed);
        Assert.Single(again.Problems);
        Assert.StartsWith("1 bundled package file could not be installed", vm.OemPackagesStatusMessage);
    }

    [Fact]
    public async Task Page_WithoutOemPackages_SaysNotAvailable_DoesNotThrow()
    {
        var vm = await CreateViewModelAsync(null);
        vm.SelectToolbarAction(MainShellViewModel.OemPackageManagerSectionKey);

        Assert.Empty(vm.FilteredOemPackages);
        Assert.Equal("OEM packages are not available on this tablet.", vm.OemPackagesSummaryText);

        await vm.CheckOemPackagePathsAsync(new[] { "x.gseoem" });
        Assert.Equal("OEM packages are not available on this tablet.", vm.OemPackagesStatusMessage);
        Assert.Empty(vm.OemInstallCandidates);
    }
}
