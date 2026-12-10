using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GseTechPro.App.Services;
using GseTechPro.App.ViewModels;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Simulator;
using GseTechPro.Oem;
using Xunit;
using Xunit.Abstractions;

namespace GseTechPro.App.Tests;

/// <summary>
/// End-to-end verification of ADR-015's Allison slice on the simulator. Uses the real
/// <c>tools/oem-packager/base/allison-0.1.0/allison-0.1.0.gseoem</c> (the packager's Allison base) when present (walking up from the test assembly
/// to the repo root); every scenario installs into a fresh temp store root, never the real
/// ProgramData location. All bus traffic is through the simulated Allison ECU.
/// </summary>
public sealed class OemAllisonEndToEndTests : IDisposable
{
    private const string PackageRelativePath = "tools/oem-packager/base/allison-0.1.0/allison-0.1.0.gseoem";
    private const string PackageId = "allison";

    private readonly ITestOutputHelper _output;
    private readonly string _temp;

    public OemAllisonEndToEndTests(ITestOutputHelper output)
    {
        _output = output;
        _temp = Path.Combine(Path.GetTempPath(), "gse-oem-e2e", Guid.NewGuid().ToString("N"));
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

    // ---------- fixtures ----------

    private string RealPackage()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, PackageRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                _output.WriteLine($"Using package: {candidate}");
                return candidate;
            }

            directory = directory.Parent;
        }

        Skip.If(true, $"Real package not found: walked up from {AppContext.BaseDirectory} looking for {PackageRelativePath}.");
        return "";
    }

    private string Root(string name = "oem") => Path.Combine(_temp, name);

    private static VehicleProfile AllisonProfile() => new()
    {
        Make = "Allison",
        Model = "Gen 3",
        Region = VehicleRegion.HeavyDuty,
        Protocol = ProtocolType.J1939,
    };

    private sealed class MiniCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<VehicleYear> GetYears() => new[] { new VehicleYear { Year = 2020 } };
        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) =>
            region == VehicleRegion.HeavyDuty && year == 2020 ? new[] { new VehicleMake { Name = "Ford" } } : Array.Empty<VehicleMake>();
        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null) =>
            region == VehicleRegion.HeavyDuty && year == 2020 && make == "Ford"
                ? new[] { new VehicleModel { Name = "F-150" } }
                : Array.Empty<VehicleModel>();
    }

    private static (OemPackageServices Services, OemModuleRegistry Registry) Bootstrap(string root, IVehicleCatalog? catalog = null)
    {
        var registry = new OemModuleRegistry();
        var services = OemPackageServices.Bootstrap(registry, catalog ?? new MiniCatalog(), root);
        Assert.Null(services.StartupError);
        return (services, registry);
    }

    private static async Task<OemPackageSession> LoadAllisonSessionAsync(OemPackageServices services)
    {
        var adapter = new DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
        await adapter.ConnectAsync();
        await services.Modules!.LoadAsync(AllisonProfile(), adapter);
        return services.Modules.ActiveSession ?? throw new InvalidOperationException("No package session was loaded.");
    }

    private static string ReadZipEntry(string packagePath, string name)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static Dictionary<string, string> ReadDescriptions(string packagePath) =>
        JsonSerializer.Deserialize<List<OemDtc>>(ReadZipEntry(packagePath, "dtcs.json"), OemPackageJson.Options)!
            .Where(d => !string.IsNullOrWhiteSpace(d.Description))
            .GroupBy(d => d.DisplayCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Description!, StringComparer.OrdinalIgnoreCase);

    private static void WriteZipEntry(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        stream.Write(data, 0, data.Length);
    }

    private static string BuildUnsafeServicePackage(string path)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["ecus.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[] { new OemEcu { Id = "ecu-a", Name = "Fake ECU (test data)" } })),
            ["dtcs.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemDtc { DisplayCode = "FAKE-0001", Description = "Fake test description" },
            })),
            ["pids.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemPid { Id = "fake_pid_1", Name = "Fake output speed", Unit = "rpm" },
            })),
            ["services.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemServiceTemplate
                {
                    Id = "clear_all",
                    Name = "Clear DTCs (fake)",
                    ServiceId = "uds.0x14",
                    IsStateChanging = true,
                    // Deliberately missing: RequiredCapability and SafetyWarningRefs.
                },
            })),
            ["vehicles.json"] = Encoding.UTF8.GetBytes(OemPackageJson.SerializeList(new[]
            {
                new OemVehicleEntry { Year = 2020, Make = "FakeMake", Model = "FakeModel", Region = VehicleRegion.HeavyDuty },
            })),
        };
        var manifest = new OemPackageManifest
        {
            FormatVersion = 1,
            Id = "test.unsafe",
            Name = "Unsafe Test Package",
            Version = SemanticVersion.Parse("0.1.0"),
            EngineApiMin = SemanticVersion.Parse("1.0.0"),
            EngineApiMax = SemanticVersion.Parse("1.9.0"),
            Tier = 1,
            Match = new OemMatchRules { Makes = new[] { "FakeMake" } },
            Capabilities = new[] { "read_dtc" },
            Files = files.Select(f => new OemFileEntry
            {
                Path = f.Key,
                Sha256 = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(),
                SizeBytes = f.Value.Length,
            }).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(),
            Source = "Obvious fake test data",
            CoverageNote = "TODO: needs spec from manual",
        };
        using (var stream = File.Create(path))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "manifest.json", Encoding.UTF8.GetBytes(OemPackageJson.SerializeManifest(manifest)));
            foreach (var (name, data) in files)
                WriteZipEntry(zip, name, data);
        }

        return path;
    }

    // ---------- scenario A ----------

    [SkippableFact]
    public async Task ScenarioA_Install_ThenRegistryOrder_AndThreeComponentVehicles()
    {
        var package = RealPackage();
        var (services, registry) = Bootstrap(Root());

        using (services)
        {
            var sw = Stopwatch.StartNew();
            var installed = await services.Store!.InstallAsync(package);
            sw.Stop();
            _output.WriteLine($"Install of {PackageId} 0.1.0 (257 DTCs, 682 PIDs): {sw.ElapsedMilliseconds} ms");
            Assert.Equal(PackageId, installed.Id);
            Assert.Equal("0.1.0", installed.Version.ToString());
            Assert.Equal(0, installed.Tier);

            Assert.Equal(new[] { PackageOemModuleSet.ModuleId, GenericOemModule.ModuleId }, registry.Modules.Select(m => m.Id));
            Assert.IsType<PackageOemModuleSet>(registry.Resolve(AllisonProfile()));
            Assert.IsType<GenericOemModule>(registry.Resolve(new VehicleProfile { Make = "Toyota", Region = VehicleRegion.Asian }));
            var module = Assert.Single(services.Modules!.Modules);
            Assert.Equal(PackageId, module.Id);

            var swCatalog = Stopwatch.StartNew();
            await services.VehicleCatalog.LoadAsync();
            swCatalog.Stop();
            _output.WriteLine($"Catalog merge + vehicles.json hash verification: {swCatalog.ElapsedMilliseconds} ms");
            Assert.Contains(services.VehicleCatalog.GetMakes(VehicleRegion.HeavyDuty, year: null), m => m.Name == "Allison");
            var models = services.VehicleCatalog.GetModels(VehicleRegion.HeavyDuty, year: null, make: "Allison")
                .Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "Gen 3", "Gen 4 1K/2K", "Gen 4 3K/4K" }, models);

            // The year-less entries are visible only when the catalog is asked with year=null.
            Assert.DoesNotContain(services.VehicleCatalog.GetMakes(VehicleRegion.HeavyDuty, year: 2020), m => m.Name == "Allison");

            var swIndex = Stopwatch.StartNew();
            var hit = services.Store.FindDtc(PackageId, "C1312");
            swIndex.Stop();
            _output.WriteLine($"First indexed DTC lookup (index built on install): {swIndex.ElapsedMilliseconds} ms");
            Assert.NotNull(hit);
            Assert.Equal("Retarder Request Sensor Failed Low", hit!.Description);
            Assert.Equal("0.1.0", hit.Version.ToString());
        }
    }

    [SkippableFact]
    public async Task ScenarioA_YearlessAllisonEntries_AreReachableThroughTheYearNotSpecifiedChoice()
    {
        var package = RealPackage();
        var (services, registry) = Bootstrap(Root(), new MiniCatalog());
        using (services)
        {
            await services.Store!.InstallAsync(package);
            var selector = new VehicleSelectorModel(services.VehicleCatalog, VehicleRegion.HeavyDuty, "Truck");
            await selector.InitializeAsync();

            // All three Allison entries have year=null (no invented years). The normal year cascade does not
            // list them, but the selector offers an explicit "Year not specified" choice for such entries.
            Assert.Equal(new[] { 2020 }, selector.Years.ToArray());
            Assert.Equal(new[] { "2020", VehicleSelectorModel.YearNotSpecifiedText }, selector.YearItems.ToArray());
            Assert.Equal("Year not specified", selector.YearItems[^1]);

            selector.SelectedYearIndex = 0; // 2020: still no Allison
            Assert.DoesNotContain("Allison", selector.Makes);
            Assert.False(selector.IsSaveEnabled);

            selector.SelectedYearIndex = selector.YearItems.Count - 1;
            Assert.True(selector.IsYearNotSpecifiedSelected);
            Assert.Equal(new[] { "Allison" }, selector.Makes.ToArray());
            selector.SelectedMakeIndex = 0;
            Assert.Equal(new[] { "Gen 3", "Gen 4 1K/2K", "Gen 4 3K/4K" }, selector.Models.OrderBy(n => n, StringComparer.Ordinal).ToArray());
            selector.SelectedModelIndex = selector.Models.IndexOf("Gen 3");
            Assert.True(selector.IsSaveEnabled);
            Assert.Equal("Year not specified › Allison › Gen 3", selector.SelectionSummary);

            var profile = selector.BuildProfile();
            Assert.NotNull(profile);
            Assert.Null(profile!.Year);
            Assert.Equal("Allison", profile.Make);
            Assert.Equal("Gen 3", profile.Model);
            Assert.Equal(VehicleRegion.HeavyDuty, profile.Region);
            Assert.Equal(VehicleProfileSource.Manual, profile.Source);
            Assert.Null(profile.Vin);
            Assert.Null(profile.Protocol);

            // The saved (year-less) profile resolves to the Allison package module and shows the package badge.
            Assert.IsType<PackageOemModuleSet>(registry.Resolve(profile));
            var adapter = new DiagnosticAdapterFactory().CreateSimulator(ProtocolType.J1939, seed: null);
            await adapter.ConnectAsync();
            await services.Modules!.LoadAsync(profile, adapter);
            var session = services.Modules.ActiveSession ?? throw new InvalidOperationException("No package session was loaded.");
            Assert.Equal(PackageId, session.PackageId);
            Assert.Equal("DTC only", session.TierBadge);
        }
    }
    // ---------- scenario B ----------

    [SkippableFact]
    public async Task ScenarioB_AllisonProfileResolvesToPackage_AndLoadsTier0Session()
    {
        var package = RealPackage();
        var (services, registry) = Bootstrap(Root());
        using (services)
        {
            await services.Store!.InstallAsync(package);

            Assert.IsType<PackageOemModuleSet>(registry.Resolve(AllisonProfile()));
            Assert.IsType<GenericOemModule>(registry.Resolve(new VehicleProfile { Make = "Toyota", Region = VehicleRegion.Asian }));

            var session = await LoadAllisonSessionAsync(services);
            Assert.Equal(PackageId, session.PackageId);
            Assert.Equal("Allison Transmission (Gen 3, Gen 4)", session.PackageName);
            Assert.Equal("0.1.0", session.Version.ToString());
            Assert.Equal(0, session.Tier);
            Assert.Equal("DTC only", session.TierBadge);
            Assert.True(session.IsSimulatedAdapter);
            Assert.Equal("TCM", Assert.Single(session.Ecus).Id);
            Assert.Equal(682, session.Pids.Count);
            Assert.Equal(257, session.Dtcs.Count);
            Assert.Empty(session.Services);
        }
    }

    // ---------- scenario C ----------

    [SkippableFact]
    public async Task ScenarioC_RawAndAdapterDtcReads_GetPackageTextOrNothing()
    {
        var package = RealPackage();
        var (services, _) = Bootstrap(Root());
        using (services)
        {
            await services.Store!.InstallAsync(package);
            var session = await LoadAllisonSessionAsync(services);
            var descriptions = ReadDescriptions(package);
            const string unknown = "C1399"; // valid UDS/OBD-II code deliberately not in the package
            Assert.False(descriptions.ContainsKey(unknown));

            var ecu = new AllisonSimEcu(udsDtcs: new[]
            {
                new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
                new SimulatedUdsDtc("C1313", UdsDtcStatus.PendingDtc),
                new SimulatedUdsDtc(unknown, 0x00),
            });
            var raw = new SimulatedRawChannel(ecu);
            var addressing = new DiagnosticChannelAddressing { Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8 };
            var handle = await raw.OpenChannelAsync(addressing);
            var response = await raw.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
            await raw.CloseAsync(handle);

            Assert.False(response.IsNegative);
            Assert.True(response.IsSimulated);
            var readouts = UdsDecoder.DecodeReadDtcInformation(response.Data);
            Assert.Equal(new[] { "C1312", "C1313", unknown }, readouts.Select(d => d.Code).ToArray());
            Assert.Equal(new[] { DtcStatus.Active, DtcStatus.Pending, DtcStatus.Stored }, readouts.Select(d => d.Status).ToArray());

            var adapter = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 7, overrideObd2Dtcs: new[]
            {
                new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
                new SimulatedUdsDtc("C1313", UdsDtcStatus.PendingDtc),
                new SimulatedUdsDtc(unknown, 0x00),
            });
            await adapter.ConnectAsync();
            var adapterDtcs = await adapter.ReadDTCsAsync();
            Assert.Equal(new[] { "C1312", "C1313", unknown }, adapterDtcs.Select(d => d.Code).ToArray());

            foreach (var code in new[] { "C1312", "C1313", unknown })
            {
                var dtc = session.LookupDtc(code);
                var text = OemDtcText.Resolve(session, code)!;
                if (code == unknown)
                {
                    Assert.Null(dtc);
                    Assert.False(text.HasPackageText);
                    Assert.Null(text.Description);
                    Assert.Equal("no description in package Allison Transmission (Gen 3, Gen 4)", text.Note);
                }
                else
                {
                    Assert.NotNull(dtc);
                    Assert.Equal(descriptions[code], dtc!.Description);
                    Assert.True(text.HasPackageText);
                    Assert.Equal(descriptions[code], text.Description);
                    Assert.Equal(
                        $"Allison Transmission (Gen 3, Gen 4) v0.1.0 (DTC only) — {dtc.Source}",
                        text.Citation);
                    Assert.Contains("NEXIQ", text.Citation);
                }
            }

            await adapter.DisconnectAsync();
        }
    }

    // ---------- scenario D ----------

    [SkippableFact]
    public async Task ScenarioD_SafetyGate_RefusesWithoutAllFourInputs_ReadOnlyPasses_SimulatedClearAllowed()
    {
        _ = RealPackage(); // this scenario uses the simulator plus a synthetic package fixture
        var ecu = new AllisonSimEcu(udsDtcs: new[] { new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc) });
        var raw = new SimulatedRawChannel(ecu);
        var handle = await raw.OpenChannelAsync(new DiagnosticChannelAddressing
        {
            Protocol = ProtocolType.UDS, RequestId = 0x7E0, ResponseId = 0x7E8,
        });

        var gated = new PolicyGatedRawChannel(raw, new UdsPolicyRequest());

        // Read-only services pass with no gate inputs at all.
        var dtcRead = await gated.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
        Assert.False(dtcRead.IsNegative);
        Assert.True(dtcRead.IsSimulated);
        Assert.Single(UdsDecoder.DecodeReadDtcInformation(dtcRead.Data));
        var didRead = await gated.SendRequestAsync(handle, new byte[] { 0x22, 0x01, 0x00 }, 3000);
        Assert.False(didRead.IsNegative);
        Assert.Equal(0x62, didRead.Data[0]);

        foreach (var service in new byte[] { 0x14, 0x2E, 0x31, 0x34 })
        {
            var refused = await gated.SendRequestAsync(handle, new[] { service, (byte)0xFF, (byte)0xFF, (byte)0xFF }, 3000);
            Assert.True(refused.IsNegative);
            Assert.Equal("policyRefused", refused.Negative!.Name);
            Assert.Equal(UdsNrc.ServiceNotSupported, refused.Negative.Nrc);
            Assert.True(refused.IsSimulated);
        }

        // DTCs were not cleared by the refused clear request.
        var afterRefusal = UdsDecoder.DecodeReadDtcInformation(
            (await gated.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000)).Data);
        Assert.Single(afterRefusal);

        var allGates = new UdsPolicyRequest
        {
            PackageCapabilities = new[] { "clear_dtc" },
            RequiredCapability = "clear_dtc",
            AppPolicyAllowsStateChanging = true,
            HasSafetyWarning = true,
            UserConfirmed = true,
        };
        foreach (var missing in new[]
                 {
                     allGates with { PackageCapabilities = Array.Empty<string>() },
                     allGates with { AppPolicyAllowsStateChanging = false },
                     allGates with { HasSafetyWarning = false },
                     allGates with { UserConfirmed = false },
                 })
        {
            var refused = await new PolicyGatedRawChannel(raw, missing)
                .SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);
            Assert.True(refused.IsNegative);
            Assert.Equal("policyRefused", refused.Negative!.Name);
        }

        // Unknown services stay refused even with every gate satisfied.
        var unknownService = await new PolicyGatedRawChannel(raw, allGates)
            .SendRequestAsync(handle, new byte[] { 0x34, 0x00, 0x00, 0x00 }, 3000);
        Assert.True(unknownService.IsNegative);
        Assert.Equal("policyRefused", unknownService.Negative!.Name);

        // All four inputs but no simulator knob: the simulator still refuses the clear.
        var knobOff = await new PolicyGatedRawChannel(raw, allGates)
            .SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);
        Assert.True(knobOff.IsNegative);
        Assert.Equal("policyRefused", knobOff.Negative!.Name);
        Assert.Single(UdsDecoder.DecodeReadDtcInformation(
            (await gated.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000)).Data));

        // All four inputs plus the explicit simulator-only knob: the clear reaches the simulator
        // and is provenance-flagged.
        raw.SetAllowStateChanging(handle, true);
        var cleared = await new PolicyGatedRawChannel(raw, allGates)
            .SendRequestAsync(handle, UdsDecoder.EncodeClearDiagnosticInformation(), 3000);
        Assert.False(cleared.IsNegative);
        Assert.Equal(0x54, cleared.Data[0]);
        Assert.True(cleared.IsSimulated);
        var afterClear = await gated.SendRequestAsync(handle, UdsDecoder.EncodeReadDtcInformation(), 3000);
        Assert.Empty(UdsDecoder.DecodeReadDtcInformation(afterClear.Data));
    }

    [SkippableFact]
    public async Task ScenarioD_PackageWithStateChangingServiceWithoutCapabilityOrWarning_IsRejected()
    {
        _ = RealPackage();
        var unsafePackage = BuildUnsafeServicePackage(Path.Combine(_temp, "unsafe.gseoem"));
        var loader = new OemPackageLoader();
        var report = loader.ValidateDetailed(unsafePackage);

        Assert.False(report.Result.IsValid);
        Assert.Contains(report.Result.Errors, e => e.Contains("required_capability", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Result.Errors, e => e.Contains("safety_warning_refs", StringComparison.OrdinalIgnoreCase));
        _output.WriteLine(string.Join(" | ", report.Result.Errors));

        var store = new OemPackageStore(Root("unsafe-store"), new OemPackageLoader());
        var thrown = await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(unsafePackage));
        Assert.Contains("required_capability", thrown.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.List());
    }

    // ---------- scenario E ----------

    [SkippableFact]
    public async Task ScenarioE_UpgradeReloadRollbackRemove_AndDowngradeRefusal()
    {
        var package = RealPackage();
        var upgraded = CopyWithVersion(package, Path.Combine(_temp, "allison-0.2.0.gseoem"), "0.2.0");
        var (services, registry) = Bootstrap(Root());
        using (services)
        {
            await services.Store!.InstallAsync(package);
            Assert.Equal("0.1.0", Assert.Single(services.Modules!.Modules).Version.ToString());

            var sw = Stopwatch.StartNew();
            await services.Store.InstallAsync(upgraded);
            sw.Stop();
            _output.WriteLine($"Install/upgrade of synthetic 0.2.0: {sw.ElapsedMilliseconds} ms");
            Assert.Equal("0.2.0", services.Store.Get(PackageId)!.Version.ToString());
            Assert.Equal("0.1.0", services.Store.Get(PackageId)!.PreviousVersion);

            var downgrade = await Assert.ThrowsAsync<OemPackageException>(() => services.Store.InstallAsync(package));
            Assert.Contains("Refusing to downgrade", downgrade.Message, StringComparison.OrdinalIgnoreCase);

            // Store changes raise PackagesChanged; the registry loader rebuilds the package set in place.
            Assert.IsType<PackageOemModuleSet>(registry.Resolve(AllisonProfile()));
            Assert.Equal("0.2.0", Assert.Single(services.Modules!.Modules).Version.ToString());

            await services.Store.RollbackAsync(PackageId);
            Assert.Equal("0.1.0", Assert.Single(services.Modules.Modules).Version.ToString());

            await services.Store.RemoveAsync(PackageId);
            Assert.Empty(services.Modules.Modules);
            Assert.IsType<GenericOemModule>(registry.Resolve(AllisonProfile()));
        }
    }

    // ---------- scenario F ----------

    [SkippableFact]
    public async Task ScenarioF_TamperedByte_IsRejectedByHash_AndIdempotentInstallIsStable()
    {
        var package = RealPackage();
        var tampered = CopyWithMutation(package, Path.Combine(_temp, "tampered.gseoem"), "dtcs.json",
            bytes => { bytes[200] ^= 0x20; return bytes; });
        var loader = new OemPackageLoader();
        var report = loader.ValidateDetailed(tampered);
        Assert.False(report.Result.IsValid);
        Assert.Contains(report.Result.Errors, e => e.Contains("SHA-256 mismatch", StringComparison.OrdinalIgnoreCase));
        _output.WriteLine(string.Join(" | ", report.Result.Errors));

        var (services, _) = Bootstrap(Root());
        using (services)
        {
            var store = services.Store!;
            var rejected = await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(tampered));
            Assert.Contains("SHA-256 mismatch", rejected.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(store.List());

            await store.InstallAsync(package);
            var first = store.FindDtc(PackageId, "C1312");
            await store.InstallAsync(package); // identical re-install is idempotent
            var second = store.FindDtc(PackageId, "C1312");
            Assert.Equal(first, second);
            Assert.Single(store.List());
            Assert.Equal("Retarder Request Sensor Failed Low", second!.Description);
        }
    }

    // ---------- zip helpers ----------

    private static string CopyWithVersion(string source, string destination, string version) => CopyWithMutation(
        source, destination, "manifest.json",
        bytes =>
        {
            var json = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!;
            json["version"] = version;
            return Encoding.UTF8.GetBytes(json.ToJsonString());
        });

    private static string CopyWithMutation(string source, string destination, string entryName, Func<byte[], byte[]> mutate)
    {
        using var input = ZipFile.OpenRead(source);
        using var stream = File.Create(destination);
        using var output = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var entry in input.Entries)
        {
            byte[] data;
            using (var reader = new BinaryReader(entry.Open()))
                data = reader.ReadBytes((int)entry.Length);
            WriteZipEntry(output, entry.FullName, entry.FullName == entryName ? mutate(data) : data);
        }

        return destination;
    }
}

