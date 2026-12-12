using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.Oem.Tests;

internal sealed class TestRegistry : IOemModuleRegistry
{
    private readonly List<IOemModule> _modules = new();
    public IReadOnlyList<IOemModule> Modules => _modules.ToArray();

    public void Register(IOemModule module)
    {
        var index = _modules.FindIndex(m => m.Id == module.Id);
        if (index >= 0)
            _modules[index] = module;
        else
            _modules.Add(module);
    }

    public IOemModule? Resolve(VehicleProfile? profile) => profile is null ? null : _modules.FirstOrDefault(m => m.CanHandle(profile));
}

internal sealed class GenericFallback : IOemModule
{
    public string Id => "gse.generic";
    public VehicleRegion? Region => null;
    public IReadOnlyList<string> SupportedMakes { get; } = Array.Empty<string>();
    public Task LoadAsync(VehicleProfile profile, IDiagnosticAdapter adapter, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class FakeAdapter : IDiagnosticAdapter
{
    private readonly string[] _ecuIds;
    public FakeAdapter(params string[] ecuIds) => _ecuIds = ecuIds;
    public string Name => "Fake";
    public bool IsConnected { get; set; } = true;
    public bool IsSimulated => true;
    public IReadOnlyList<ProtocolType> SupportedProtocols { get; } = new[] { ProtocolType.UDS };
    public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task DisconnectAsync() => Task.CompletedTask;
    public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DtcReadout>>(Array.Empty<DtcReadout>());
    public Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<PidValue>>(Array.Empty<PidValue>());
    public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) => Task.FromResult<FreezeFrameData?>(null);
    public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new VehicleInfo { Protocol = ProtocolType.UDS, Ecus = _ecuIds.Select(id => new EcuInfo { Id = id }).ToArray() });
    public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived { add { } remove { } }
}

public class PackageOemModuleTests
{
    private static PackageOemModule Module(Action<PackageBuilder>? tweak = null, OemMatchRules? match = null)
    {
        var b = PackageBuilder.Default();
        if (match is not null)
            b.Match = match;
        tweak?.Invoke(b);
        return new PackageOemModule(b.BuildManifest(), "unused");
    }

    private static VehicleProfile Profile(string? make = "FakeMake", int? year = 2020, VehicleRegion? region = VehicleRegion.HeavyDuty, ProtocolType? protocol = null) =>
        new() { Make = make, Year = year, Region = region, Protocol = protocol };

    [Fact]
    public void Identity_ComesFromManifest()
    {
        var m = Module(match: new OemMatchRules { Makes = new[] { "FakeMake", "OtherMake" }, Regions = new[] { VehicleRegion.HeavyDuty } });
        Assert.Equal("test.fake", m.Id);
        Assert.Equal(VehicleRegion.HeavyDuty, m.Region);
        Assert.Equal(new[] { "FakeMake", "OtherMake" }, m.SupportedMakes);
        Assert.Null(Module(match: new OemMatchRules { Regions = new[] { VehicleRegion.HeavyDuty, VehicleRegion.Domestic } }).Region);
    }

    public static IEnumerable<object?[]> CanHandleMatrix()
    {
        var any = new OemMatchRules();
        var makes = new OemMatchRules { Makes = new[] { "FakeMake" } };
        var years = new OemMatchRules { YearMin = 2015, YearMax = 2022 };
        var region = new OemMatchRules { Regions = new[] { VehicleRegion.HeavyDuty } };
        var protocols = new OemMatchRules { Protocols = new[] { ProtocolType.UDS } };
        var full = new OemMatchRules { Makes = new[] { "FakeMake" }, YearMin = 2015, YearMax = 2022, Regions = new[] { VehicleRegion.HeavyDuty }, Protocols = new[] { ProtocolType.J1939, ProtocolType.UDS } };

        yield return new object?[] { any, Profile(), true };
        yield return new object?[] { any, Profile(make: null, year: null, region: null), true };
        yield return new object?[] { makes, Profile(), true };
        yield return new object?[] { makes, Profile(make: "fakemake"), true };
        yield return new object?[] { makes, Profile(make: "  FAKEMAKE "), true };
        yield return new object?[] { makes, Profile(make: "Other"), false };
        yield return new object?[] { makes, Profile(make: null), false };
        yield return new object?[] { years, Profile(year: 2015), true };
        yield return new object?[] { years, Profile(year: 2022), true };
        yield return new object?[] { years, Profile(year: 2014), false };
        yield return new object?[] { years, Profile(year: 2023), false };
        yield return new object?[] { years, Profile(year: null), false };
        yield return new object?[] { region, Profile(), true };
        yield return new object?[] { region, Profile(region: VehicleRegion.Domestic), false };
        yield return new object?[] { region, Profile(region: null), false };
        // A Toyota built in the USA has a Domestic VIN: car regions stand in for each other, heavy duty does not.
        var car = new OemMatchRules { Makes = new[] { "FakeMake" }, Regions = new[] { VehicleRegion.Asian } };
        yield return new object?[] { car, Profile(region: VehicleRegion.Domestic), true };
        yield return new object?[] { car, Profile(region: VehicleRegion.European), true };
        yield return new object?[] { car, Profile(region: VehicleRegion.HeavyDuty), false };
        yield return new object?[] { car, Profile(make: "Other", region: VehicleRegion.Asian), false };
        yield return new object?[] { car with { Makes = Array.Empty<string>() }, Profile(region: VehicleRegion.Domestic), false };
        yield return new object?[] { protocols, Profile(protocol: ProtocolType.UDS), true };
        yield return new object?[] { protocols, Profile(protocol: ProtocolType.J1939), false };
        yield return new object?[] { protocols, Profile(protocol: null), true };
        yield return new object?[] { full, Profile(protocol: ProtocolType.J1939), true };
        yield return new object?[] { full, Profile(year: 2030), false };
    }

    [Theory]
    [MemberData(nameof(CanHandleMatrix))]
    public void CanHandle_AppliesMatchRules(OemMatchRules rules, VehicleProfile profile, bool expected) =>
        Assert.Equal(expected, Module(match: rules).CanHandle(profile));

    [Fact]
    public void CanHandle_NullProfile_IsFalse() => Assert.False(Module().CanHandle(null));

    [Fact]
    public void Set_PicksHighestPriority_ThenVersion_ThenId()
    {
        PackageOemModule Make(string id, int priority, string version) =>
            Module(b => { b.Id = id; b.Priority = priority; b.Version = version; });

        var set = new PackageOemModuleSet();
        set.Update(new[] { Make("b.pkg", 1, "1.0.0"), Make("a.pkg", 5, "1.0.0"), Make("c.pkg", 5, "2.0.0"), Make("d.pkg", 5, "2.0.0") });

        Assert.Equal(new[] { "c.pkg", "d.pkg", "a.pkg", "b.pkg" }, set.Modules.Select(m => m.Id));
        Assert.Equal("c.pkg", set.Select(Profile())!.Id);
        Assert.True(set.CanHandle(Profile()));
        Assert.Null(set.Select(Profile(make: "Nope")));
        Assert.False(set.CanHandle(Profile(make: "Nope")));
        Assert.Equal(new[] { "FakeMake" }, set.SupportedMakes);
    }

    [Fact]
    public void Set_PriorityBeatsAnAnyMakePackage_OnlyWhenHigher()
    {
        var generalist = Module(b => { b.Id = "wide"; b.Priority = 0; b.Match = new OemMatchRules(); });
        var specific = Module(b => { b.Id = "narrow"; b.Priority = 10; });
        var set = new PackageOemModuleSet();
        set.Update(new[] { generalist, specific });

        Assert.Equal("narrow", set.Select(Profile())!.Id);
        Assert.Equal("wide", set.Select(Profile(make: "Other"))!.Id);
        Assert.Empty(set.SupportedMakes);
    }

    [Fact]
    public async Task LoadAsync_ExposesPackageContent_AndEcuMatch()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        var info = await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var manifest = store.GetActiveManifests().Single();
        var module = new PackageOemModule(manifest with { Match = manifest.Match with { EcuIds = new[] { "ecu-a" } } }, info.InstallPath, store.Loader);

        await module.LoadAsync(Profile(), new FakeAdapter("ecu-a", "other"));

        var session = module.Session!;
        Assert.Equal("test.fake", session.PackageId);
        Assert.Equal("PIDs", session.TierBadge);
        Assert.True(session.IsSimulatedAdapter);
        Assert.Equal(2, session.Pids.Count);
        Assert.Equal("Fake hydraulic pressure low", session.LookupDtc("fake-0001")!.Description);
        Assert.Null(session.LookupDtc("FAKE-7777"));
        Assert.Equal(new[] { "ecu-a" }, session.MatchedEcuIds);
        Assert.True(session.EcuRulesSatisfied);
    }

    [Fact]
    public async Task LoadAsync_EcuRuleNotSatisfied_IsReported_AndDisconnectedAdapterLeavesItUnknown()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        var info = await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var manifest = store.GetActiveManifests().Single();
        var module = new PackageOemModule(manifest with { Match = manifest.Match with { EcuIds = new[] { "ecu-a" } } }, info.InstallPath, store.Loader);

        await module.LoadAsync(Profile(), new FakeAdapter("something-else"));
        Assert.False(module.Session!.EcuRulesSatisfied);

        await module.LoadAsync(Profile(), new FakeAdapter { IsConnected = false });
        Assert.Null(module.Session!.EcuRulesSatisfied);
        Assert.Null(module.Session.ReportedEcuIds);
    }

    [Fact]
    public async Task LoadAsync_TamperedInstall_Throws()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        var info = await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var path = Path.Combine(info.InstallPath, "dtcs.json");
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 2] ^= 1;
        File.WriteAllBytes(path, bytes);
        var module = new PackageOemModule(store.GetActiveManifests().Single(), info.InstallPath, store.Loader);

        await Assert.ThrowsAsync<OemPackageException>(() => module.LoadAsync(Profile(), new FakeAdapter()));
    }
}

public class OemPackageRegistryLoaderTests
{
    private static (OemPackageStore Store, TestRegistry Registry, OemPackageRegistryLoader Loader) Setup(TempDir dir, bool auto = true)
    {
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        var registry = new TestRegistry();
        var loader = new OemPackageRegistryLoader(store, registry, autoReload: auto);
        return (store, registry, loader);
    }

    private static VehicleProfile Profile(string make) => new() { Make = make, Region = VehicleRegion.HeavyDuty, Year = 2020 };

    [Fact]
    public async Task Initialize_RegistersPackagesBeforeGenericFallback()
    {
        using var dir = new TempDir();
        var (store, registry, loader) = Setup(dir);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));

        loader.Initialize();
        registry.Register(new GenericFallback());

        Assert.Equal(new[] { PackageOemModuleSet.ModuleId, "gse.generic" }, registry.Modules.Select(m => m.Id));
        Assert.Equal(PackageOemModuleSet.ModuleId, registry.Resolve(Profile("FakeMake"))!.Id);
        Assert.Equal("gse.generic", registry.Resolve(Profile("Unrelated"))!.Id);
        Assert.Equal("test.fake", loader.Resolve(Profile("FakeMake"))!.Id);
    }

    [Fact]
    public async Task Reload_PicksUpInstalledAndRemovedPackages_WithoutChangingOrder()
    {
        using var dir = new TempDir();
        var (store, registry, loader) = Setup(dir, auto: false);
        loader.Initialize();
        registry.Register(new GenericFallback());
        Assert.Equal("gse.generic", registry.Resolve(Profile("FakeMake"))!.Id);

        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        Assert.Equal("gse.generic", registry.Resolve(Profile("FakeMake"))!.Id); // not reloaded yet

        loader.Reload();
        Assert.Equal(PackageOemModuleSet.ModuleId, registry.Resolve(Profile("FakeMake"))!.Id);
        Assert.Equal(new[] { PackageOemModuleSet.ModuleId, "gse.generic" }, registry.Modules.Select(m => m.Id));

        await store.RemoveAsync("test.fake");
        loader.Reload();
        Assert.Equal("gse.generic", registry.Resolve(Profile("FakeMake"))!.Id);
        Assert.Empty(loader.Modules.Modules);
    }

    [Fact]
    public async Task AutoReload_FollowsStoreEvents_UntilDisposed()
    {
        using var dir = new TempDir();
        var (store, registry, loader) = Setup(dir);
        loader.Initialize();
        registry.Register(new GenericFallback());

        await store.InstallAsync(PackageBuilder.Default(version: "0.1.0").BuildZip(dir.File("a.gseoem")));
        Assert.NotNull(loader.Resolve(Profile("FakeMake")));

        await store.InstallAsync(PackageBuilder.Default(version: "0.2.0").BuildZip(dir.File("b.gseoem")));
        Assert.Equal("0.2.0", loader.Resolve(Profile("FakeMake"))!.Version.ToString());

        await store.RollbackAsync("test.fake");
        Assert.Equal("0.1.0", loader.Resolve(Profile("FakeMake"))!.Version.ToString());

        loader.Dispose();
        await store.RemoveAsync("test.fake");
        Assert.NotNull(loader.Resolve(Profile("FakeMake"))); // no longer following
    }

    [Fact]
    public async Task Reload_MultiplePackages_ResolveByPriority()
    {
        using var dir = new TempDir();
        var (store, registry, loader) = Setup(dir);
        loader.Initialize();
        var low = PackageBuilder.Default("pkg.low"); low.Priority = 1;
        var high = PackageBuilder.Default("pkg.high"); high.Priority = 9;
        await store.InstallAsync(low.BuildZip(dir.File("low.gseoem")));
        await store.InstallAsync(high.BuildZip(dir.File("high.gseoem")));

        Assert.Equal("pkg.high", loader.Resolve(Profile("FakeMake"))!.Id);
        Assert.Equal(new[] { "pkg.high", "pkg.low" }, loader.Modules.Modules.Select(m => m.Id));
        Assert.Single(registry.Modules);
    }

    [Fact]
    public async Task Reload_KeepsModuleInstance_ForUnchangedVersion()
    {
        using var dir = new TempDir();
        var (store, _, loader) = Setup(dir, auto: false);
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        loader.Reload();
        var first = loader.Modules.Modules.Single();
        loader.Reload();
        Assert.Same(first, loader.Modules.Modules.Single());
    }

    [Fact]
    public async Task SetLoadAsync_RecordsActiveSession()
    {
        using var dir = new TempDir();
        var (store, _, loader) = Setup(dir);
        loader.Initialize();
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));

        await loader.Modules.LoadAsync(Profile("FakeMake"), new FakeAdapter("ecu-a"));

        Assert.Equal("test.fake", loader.Modules.ActiveSession!.PackageId);
    }
}

public class PackageVehicleCatalogTests
{
    private sealed class InnerCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<VehicleYear> GetYears() => new[] { new VehicleYear { Year = 2021 }, new VehicleYear { Year = 2019 } };
        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) =>
            region == VehicleRegion.HeavyDuty ? new[] { new VehicleMake { Name = "Alpha" } } : Array.Empty<VehicleMake>();
        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null) =>
            region == VehicleRegion.HeavyDuty && make == "Alpha" ? new[] { new VehicleModel { Name = "A1" } } : Array.Empty<VehicleModel>();
    }

    [Fact]
    public async Task PackageVehicles_AreMergedIntoCatalog()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var catalog = new PackageVehicleCatalog(new InnerCatalog(), new OemPackageVehicleProvider(store));

        await catalog.LoadAsync();

        Assert.Equal(new[] { 2021, 2020, 2019 }, catalog.GetYears().Select(y => y.Year));
        Assert.Equal(new[] { "Alpha", "FakeMake" }, catalog.GetMakes(VehicleRegion.HeavyDuty).Select(m => m.Name));
        Assert.Equal(new[] { "FakeMake" }, catalog.GetMakes(VehicleRegion.HeavyDuty, 2020).Select(m => m.Name).Except(new[] { "Alpha" }));
        Assert.Equal(new[] { "FakeModel" }, catalog.GetModels(VehicleRegion.HeavyDuty, 2020, "fakemake").Select(m => m.Name));
        Assert.Equal(new[] { "A1" }, catalog.GetModels(VehicleRegion.HeavyDuty, 2021, "Alpha").Select(m => m.Name));
        Assert.Empty(catalog.GetMakes(VehicleRegion.Domestic));
    }

    [Fact]
    public async Task MakesWithoutVehicles_CanStillBeSelected()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        var b = PackageBuilder.Default();
        b.Match = new OemMatchRules { Makes = new[] { "FakeMake", "Bare" }, Regions = new[] { VehicleRegion.HeavyDuty } };
        await store.InstallAsync(b.BuildZip(dir.File("p.gseoem")));
        var catalog = new PackageVehicleCatalog(new InnerCatalog(), new OemPackageVehicleProvider(store));

        await catalog.LoadAsync();

        Assert.Equal(new[] { "Alpha", "Bare", "FakeMake" }, catalog.GetMakes(VehicleRegion.HeavyDuty).Select(m => m.Name));
        Assert.Equal(new[] { PackageVehicleCatalog.ModelNotListedText }, catalog.GetModels(VehicleRegion.HeavyDuty, null, "Bare").Select(m => m.Name));
        Assert.Equal(new[] { "FakeModel" }, catalog.GetModels(VehicleRegion.HeavyDuty, null, "FakeMake").Select(m => m.Name));
        Assert.DoesNotContain(catalog.GetMakes(VehicleRegion.HeavyDuty, 2020), m => m.Name == "Bare");
    }

    [Fact]
    public async Task Removed_Package_NoLongerContributes_AfterReload()
    {
        using var dir = new TempDir();
        var store = new OemPackageStore(dir.File("root"), new OemPackageLoader(PackageBuilder.Engine));
        await store.InstallAsync(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        var catalog = new PackageVehicleCatalog(new InnerCatalog(), new OemPackageVehicleProvider(store));
        await catalog.LoadAsync();
        await store.RemoveAsync("test.fake");
        await catalog.LoadAsync();

        Assert.Equal(new[] { "Alpha" }, catalog.GetMakes(VehicleRegion.HeavyDuty).Select(m => m.Name));
        Assert.Equal(new[] { 2021, 2019 }, catalog.GetYears().Select(y => y.Year));
    }
}
