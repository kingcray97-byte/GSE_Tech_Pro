using System.Text;
using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.Oem.Tests;

public class OemPackageLoaderTests
{
    private static OemPackageLoader NewLoader(OemPackageLimits? limits = null) => new(PackageBuilder.Engine, limits);

    private static OemPackageValidationResult Validate(PackageBuilder b, OemPackageLimits? limits = null)
    {
        using var dir = new TempDir();
        return NewLoader(limits).Validate(b.BuildZip(dir.File("p.gseoem")));
    }

    private static void AssertError(OemPackageValidationResult result, string fragment)
    {
        Assert.False(result.IsValid, "expected the package to be rejected");
        Assert.Contains(result.Errors, e => e.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    private static byte[] FlipOneByte(byte[] data)
    {
        var copy = (byte[])data.Clone();
        copy[copy.Length / 2] ^= 0x01;
        return copy;
    }

    [Fact]
    public void WrongSize_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.TamperAfterHash["dtcs.json"] = Encoding.UTF8.GetBytes("[]");
        AssertError(Validate(b), "size");
    }

    [Fact]
    public void ValidPackage_IsValid_AndOpens()
    {
        using var dir = new TempDir();
        var path = PackageBuilder.Default().BuildZip(dir.File("p.gseoem"));
        var loader = NewLoader();

        var result = loader.Validate(path);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal("test.fake", result.Manifest!.Id);

        var opened = loader.Open(path);
        Assert.Equal(3, opened.Dtcs.Count);
        Assert.Equal(2, opened.Pids.Count);
        Assert.Single(opened.Ecus);
        Assert.Single(opened.Vehicles);
    }

    [Fact]
    public void ValidDirectory_IsValid()
    {
        using var dir = new TempDir();
        var path = PackageBuilder.Default().BuildDirectory(dir.File("unpacked"));
        var result = NewLoader().Validate(path);
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void BadHash_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.TamperAfterHash["dtcs.json"] = FlipOneByte(b.Files["dtcs.json"]);
        AssertError(Validate(b), "SHA-256 mismatch");
    }

    [Fact]
    public void BadHash_InDirectory_IsRejected()
    {
        using var dir = new TempDir();
        var b = PackageBuilder.Default();
        b.TamperAfterHash["pids.json"] = FlipOneByte(b.Files["pids.json"]);
        var result = NewLoader().Validate(b.BuildDirectory(dir.File("unpacked")));
        AssertError(result, "SHA-256 mismatch");
    }

    [Fact]
    public void MissingRequiredField_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.ManifestOverride = """{"format_version":1,"name":"x","version":"0.1.0","engine_api_min":"1.0.0","engine_api_max":"1.9.0","tier":1,"files":[]}""";
        AssertError(Validate(b), "required field 'id'");
    }

    [Fact]
    public void ManifestNotJson_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.ManifestOverride = "{ this is not json";
        AssertError(Validate(b), "not valid JSON");
    }

    [Fact]
    public void BadVersionString_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.ManifestOverride = """{"format_version":1,"id":"x","name":"x","version":"banana","engine_api_min":"1.0.0","engine_api_max":"1.9.0","tier":1,"files":[]}""";
        AssertError(Validate(b), "schema");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void BadTier_IsRejected(int tier)
    {
        var b = PackageBuilder.Default();
        b.Tier = tier;
        AssertError(Validate(b), "tier");
    }

    [Theory]
    [InlineData("Upper.Case")]
    [InlineData("../escape")]
    [InlineData("has space")]
    [InlineData("con")]
    public void UnsafePackageId_IsRejected(string id)
    {
        var b = PackageBuilder.Default();
        b.Id = id;
        AssertError(Validate(b), "id");
    }

    [Fact]
    public void MalformedContentSchema_IsRejected()
    {
        var b = PackageBuilder.Default().Put("dtcs.json", """{"not":"an array"}""");
        AssertError(Validate(b), "dtcs.json");
    }

    [Fact]
    public void WrongEngineApi_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.EngineMin = "2.0.0";
        b.EngineMax = "3.0.0";
        AssertError(Validate(b), "engine API");
    }

    [Fact]
    public void InvertedEngineRange_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.EngineMin = "1.5.0";
        b.EngineMax = "1.0.0";
        AssertError(Validate(b), "greater than engine_api_max");
    }

    [Fact]
    public void EngineApiBoundary_IsInclusive()
    {
        var b = PackageBuilder.Default();
        b.EngineMin = "1.1.0";
        b.EngineMax = "1.1.0";
        Assert.True(Validate(b).IsValid);
    }

    [Theory]
    [InlineData("../evil.json")]
    [InlineData("procedures/../../evil.json")]
    [InlineData("/abs/evil.json")]
    [InlineData("a\\b.json")]
    [InlineData("C:/evil.json")]
    public void ZipSlip_IsRejected(string entryName)
    {
        var b = PackageBuilder.Default();
        b.RawEntries.Add((entryName, Encoding.UTF8.GetBytes("{}")));
        AssertError(Validate(b), "unsafe");
    }

    [Fact]
    public async Task ZipSlip_IsNeverExtracted()
    {
        using var dir = new TempDir();
        var b = PackageBuilder.Default();
        b.RawEntries.Add(("../evil.json", Encoding.UTF8.GetBytes("{}")));
        var store = new OemPackageStore(dir.File("root"), NewLoader());
        await Assert.ThrowsAsync<OemPackageException>(() => store.InstallAsync(b.BuildZip(dir.File("p.gseoem"))));
        Assert.False(File.Exists(dir.File("evil.json")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "root", "evil.json")));
    }

    [Fact]
    public void Oversize_File_IsRejected()
    {
        var b = PackageBuilder.Default();
        var limits = new OemPackageLimits { MaxFileBytes = 64 };
        AssertError(Validate(b, limits), "per-file limit");
    }

    [Fact]
    public void Oversize_Total_IsRejected()
    {
        var b = PackageBuilder.Default();
        var limits = new OemPackageLimits { MaxTotalBytes = 100 };
        AssertError(Validate(b, limits), "total limit");
    }

    [Fact]
    public void TooManyEntries_IsRejected()
    {
        var b = PackageBuilder.Default();
        var limits = new OemPackageLimits { MaxEntries = 2 };
        AssertError(Validate(b, limits), "entries");
    }

    [Fact]
    public void ZipBomb_HighCompressionRatio_IsRejected()
    {
        var b = PackageBuilder.Default();
        var padding = new string(' ', 4 * 1024 * 1024);
        b.Put("strings/pad.txt", padding);
        AssertError(Validate(b), "compression ratio");
    }

    [Fact]
    public void DuplicateDtcCodes_AreRejected_CaseInsensitively()
    {
        var b = PackageBuilder.Default().SetDtcs(
            new OemDtc { DisplayCode = "FAKE-0001", Description = "a" },
            new OemDtc { DisplayCode = "fake-0001", Description = "b" });
        AssertError(Validate(b), "duplicate DTC display code");
    }

    [Fact]
    public void SharedNumericCode_IsAllowed()
    {
        var b = PackageBuilder.Default().SetDtcs(
            new OemDtc { DisplayCode = "FAKE-0001", NumericCode = "0001" },
            new OemDtc { DisplayCode = "FAKE-0002", NumericCode = "0001" });
        Assert.True(Validate(b).IsValid);
    }

    [Fact]
    public void VehicleReferencingMissingEcu_IsRejected()
    {
        var b = PackageBuilder.Default().SetVehicles(
            new OemVehicleEntry { Make = "FakeMake", Model = "FakeModel", EcuIds = new[] { "ecu-missing" } });
        AssertError(Validate(b), "unknown ECU id 'ecu-missing'");
    }

    [Fact]
    public void DuplicateEcuId_IsRejected()
    {
        var b = PackageBuilder.Default().SetEcus(new OemEcu { Id = "ecu-a" }, new OemEcu { Id = "ecu-a" });
        AssertError(Validate(b), "duplicate ECU id");
    }

    private static OemServiceTemplate Service(string serviceId, bool stateChanging, string? capability = null, params string[] warnings) => new()
    {
        Id = "svc-1",
        Name = "Fake service",
        ServiceId = serviceId,
        IsStateChanging = stateChanging,
        RequiredCapability = capability,
        SafetyWarningRefs = warnings,
    };

    [Fact]
    public void ReadOnlyService_IsAllowed()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x22", false));
        Assert.True(Validate(b).IsValid);
    }

    [Fact]
    public void UnknownServiceId_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x34", false));
        AssertError(Validate(b), "not in the engine whitelist");
    }

    [Theory]
    [InlineData("uds.0x01")]
    [InlineData("uds.0x04")]
    [InlineData("uds.0x08")]
    [InlineData("uds.0x0A")]
    public void ObdModeServiceId_IsRejected(string serviceId)
    {
        var b = PackageBuilder.Default().SetServices(Service(serviceId, true, "obd", "warn-1"));
        b.Capabilities.Add("obd");
        AssertError(Validate(b), "OBD II mode");
    }

    [Fact]
    public void NonUdsServiceId_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("custom.flash", false));
        AssertError(Validate(b), "unknown service id");
    }

    [Fact]
    public void StateChanging_WithoutManifestCapability_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x31", true, "actuator_test", "warn-1"));
        AssertError(Validate(b), "does not declare");
    }

    [Fact]
    public void StateChanging_WithoutSafetyWarning_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x31", true, "actuator_test"));
        b.Capabilities.Add("actuator_test");
        AssertError(Validate(b), "safety_warning_refs");
    }

    [Fact]
    public void StateChanging_WithoutRequiredCapability_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x14", true, null, "warn-1"));
        AssertError(Validate(b), "required_capability");
    }

    [Fact]
    public void StateChangingServiceMarkedReadOnly_IsRejected()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x2E", false, "write", "warn-1"));
        b.Capabilities.Add("write");
        AssertError(Validate(b), "not marked is_state_changing");
    }

    [Fact]
    public void StateChanging_FullyDeclared_IsAccepted()
    {
        var b = PackageBuilder.Default().SetServices(Service("uds.0x31", true, "actuator_test", "warn-1"));
        b.Capabilities.Add("actuator_test");
        Assert.True(Validate(b).IsValid);
    }

    [Fact]
    public void UnlistedFile_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.OmitFromManifest = true;
        AssertError(Validate(b), "not listed in the manifest");
    }

    [Fact]
    public void ListedButMissingFile_IsRejected()
    {
        var b = PackageBuilder.Default();
        var manifest = b.BuildManifest();
        b.Files.Remove("pids.json");
        b.ManifestOverride = OemPackageJson.SerializeManifest(manifest);
        AssertError(Validate(b), "missing from the package");
    }

    [Theory]
    [InlineData("tool.exe")]
    [InlineData("native.dll")]
    [InlineData("script.ps1")]
    [InlineData("notes/readme.json")]
    public void ExecutableOrUnknownFiles_AreRejected(string name)
    {
        var b = PackageBuilder.Default().Put(name, "x");
        AssertError(Validate(b), "not an allowed package file");
    }

    [Fact]
    public void ProcedureIdMustMatchFileName()
    {
        var b = PackageBuilder.Default().Put("procedures/proc-a.json",
            OemPackageJson.SerializeProcedure(new OemProcedure { Id = "proc-b", Name = "Fake procedure" }));
        AssertError(Validate(b), "must match the file name");
    }

    [Fact]
    public void Procedure_Valid_IsLoaded()
    {
        using var dir = new TempDir();
        var b = PackageBuilder.Default().Put("procedures/proc-a.json",
            OemPackageJson.SerializeProcedure(new OemProcedure { Id = "proc-a", Name = "Fake procedure", Steps = new[] { "TODO: needs spec from manual" } }));
        var opened = NewLoader().Open(b.BuildZip(dir.File("p.gseoem")));
        Assert.Single(opened.Procedures);
    }

    [Fact]
    public void TierWithoutContent_WarnsButIsValid()
    {
        using var dir = new TempDir();
        var b = PackageBuilder.Default();
        b.Tier = 2;
        var report = NewLoader().ValidateDetailed(b.BuildZip(dir.File("p.gseoem")));
        Assert.True(report.Result.IsValid);
        Assert.Contains(report.Warnings, w => w.Contains("addressing", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BadInput_NeverThrows()
    {
        using var dir = new TempDir();
        var loader = NewLoader();
        File.WriteAllText(dir.File("garbage.gseoem"), "this is not a zip");
        File.WriteAllBytes(dir.File("empty.gseoem"), Array.Empty<byte>());

        foreach (var path in new[] { dir.File("garbage.gseoem"), dir.File("empty.gseoem"), dir.File("missing.gseoem"), "", "   ", "bad\0path" })
        {
            var result = loader.Validate(path);
            Assert.False(result.IsValid);
            Assert.NotEmpty(result.Errors);
        }

        Assert.Throws<OemPackageException>(() => loader.Open(dir.File("garbage.gseoem")));
    }

    [Fact]
    public void ManifestMissing_IsRejected()
    {
        using var dir = new TempDir();
        using (var zip = System.IO.Compression.ZipFile.Open(dir.File("p.gseoem"), System.IO.Compression.ZipArchiveMode.Create))
            zip.CreateEntry("dtcs.json");
        AssertError(new OemPackageLoader(PackageBuilder.Engine).Validate(dir.File("p.gseoem")), "manifest.json is missing");
    }
}

