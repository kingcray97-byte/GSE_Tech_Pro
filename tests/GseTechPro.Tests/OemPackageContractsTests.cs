using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.Tests;

public class SemanticVersionTests
{
    [Theory]
    [InlineData("0.1.0", 0, 1, 0)]
    [InlineData("1", 1, 0, 0)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData("  1.2.3  ", 1, 2, 3)]
    [InlineData("10.20.30", 10, 20, 30)]
    public void TryParse_Valid_ReturnsParts(string text, int major, int minor, int patch)
    {
        Assert.True(SemanticVersion.TryParse(text, out var v));
        Assert.Equal(major, v.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(patch, v.Patch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.0.0-beta")]
    [InlineData("1.0.0+exp")]
    [InlineData("a.b.c")]
    [InlineData("1..2")]
    [InlineData("-1.0.0")]
    [InlineData("1.2.3.4")]
    public void TryParse_Invalid_ReturnsFalse(string text) => Assert.False(SemanticVersion.TryParse(text, out _));

    [Fact]
    public void Parse_Invalid_Throws() => Assert.Throws<FormatException>(() => SemanticVersion.Parse("not-a-version"));

    [Fact]
    public void CompareTo_OrdersByMajorThenMinorThenPatch()
    {
        Assert.True(new SemanticVersion(1, 0, 0) < new SemanticVersion(2, 0, 0));
        Assert.True(new SemanticVersion(1, 1, 0) > new SemanticVersion(1, 0, 9));
        Assert.True(new SemanticVersion(1, 0, 1) > new SemanticVersion(1, 0, 0));
        Assert.Equal(0, new SemanticVersion(1, 2, 3).CompareTo(new SemanticVersion(1, 2, 3)));
    }

    [Fact]
    public void ToString_RoundTrips()
    {
        Assert.Equal("1.2.3", new SemanticVersion(1, 2, 3).ToString());
        Assert.Equal(new SemanticVersion(1, 2, 3), SemanticVersion.Parse("1.2.3"));
    }

    [Fact]
    public void JsonConverter_SerializesAsString_AndRoundTrips()
    {
        var json = OemPackageJson.SerializeManifest(new OemPackageManifest
        {
            Id = "allison.gen3",
            Name = "Allison Gen 3",
            Version = new SemanticVersion(0, 1, 0),
            EngineApiMin = new SemanticVersion(1, 0, 0),
            EngineApiMax = new SemanticVersion(1, 9, 0),
        });
        Assert.Contains("\"version\":\"0.1.0\"", json);
        Assert.Contains("\"engine_api_min\":\"1.0.0\"", json);
        var manifest = OemPackageJson.DeserializeManifest(json);
        Assert.NotNull(manifest);
        Assert.Equal(new SemanticVersion(0, 1, 0), manifest.Version);
    }
}

public class EngineApiRangeTests
{
    [Fact]
    public void Contains_IsInclusiveOnBothEnds()
    {
        var range = new EngineApiRange(new SemanticVersion(1, 0, 0), new SemanticVersion(1, 9, 0));
        Assert.True(range.Contains(new SemanticVersion(1, 0, 0)));
        Assert.True(range.Contains(new SemanticVersion(1, 5, 0)));
        Assert.True(range.Contains(new SemanticVersion(1, 9, 0)));
        Assert.False(range.Contains(new SemanticVersion(0, 9, 0)));
        Assert.False(range.Contains(new SemanticVersion(2, 0, 0)));
    }
}

public class OemTiersTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IsValid_AcceptsDefinedTiers(int tier) => Assert.True(OemTiers.IsValid(tier));

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(99)]
    public void IsValid_RejectsUndefinedTiers(int tier) => Assert.False(OemTiers.IsValid(tier));

    [Fact]
    public void FromInt_MapsToEnum()
    {
        Assert.Equal(OemPackageTier.DescriptionsOnly, OemTiers.FromInt(0));
        Assert.Equal(OemPackageTier.Procedures, OemTiers.FromInt(3));
    }

    [Fact]
    public void Badge_ReturnsReadableText()
    {
        Assert.Equal("DTC only", OemTiers.Badge(0));
        Assert.Equal("PIDs", OemTiers.Badge(1));
        Assert.Equal("Addressing", OemTiers.Badge(2));
        Assert.Equal("Procedures", OemTiers.Badge(3));
    }
}

public class UdsPolicyTests
{
    [Theory]
    [InlineData(0x10)]
    [InlineData(0x3E)]
    [InlineData(0x19)]
    [InlineData(0x22)]
    public void Classify_ReadOnlyServices(byte serviceId)
    {
        Assert.Equal(OemServiceSafetyClass.ReadOnly, UdsPolicy.Classify(serviceId));
        Assert.True(UdsPolicy.IsReadOnly(serviceId));
        Assert.False(UdsPolicy.IsStateChanging(serviceId));
    }

    [Theory]
    [InlineData(0x14)]
    [InlineData(0x2E)]
    [InlineData(0x2F)]
    [InlineData(0x31)]
    [InlineData(0x11)]
    [InlineData(0x27)]
    public void Classify_StateChangingServices(byte serviceId)
    {
        Assert.Equal(OemServiceSafetyClass.StateChanging, UdsPolicy.Classify(serviceId));
        Assert.True(UdsPolicy.IsStateChanging(serviceId));
        Assert.False(UdsPolicy.IsReadOnly(serviceId));
    }

    [Theory]
    [InlineData(0x00)]
    [InlineData(0x34)]
    [InlineData(0xFF)]
    public void Classify_UnknownServices(byte serviceId) => Assert.Equal(OemServiceSafetyClass.Unknown, UdsPolicy.Classify(serviceId));

    [Fact]
    public void Check_ReadOnly_AlwaysAllowedWithoutConfirmation()
    {
        var decision = UdsPolicy.Check(new UdsPolicyRequest { ServiceId = 0x19 });
        Assert.True(decision.Allowed);
        Assert.False(decision.RequiresConfirmation);
    }

    [Fact]
    public void Check_Unknown_Refused()
    {
        var decision = UdsPolicy.Check(new UdsPolicyRequest { ServiceId = 0x34 });
        Assert.False(decision.Allowed);
        Assert.Equal(OemServiceSafetyClass.Unknown, decision.Classification);
        Assert.Contains("whitelist", decision.Reason);
    }

    [Theory]
    [InlineData((byte)0x01)] [InlineData((byte)0x02)] [InlineData((byte)0x03)] [InlineData((byte)0x04)]
    [InlineData((byte)0x05)] [InlineData((byte)0x06)] [InlineData((byte)0x07)] [InlineData((byte)0x08)]
    [InlineData((byte)0x09)] [InlineData((byte)0x0A)]
    public void Check_ObdMode_RefusedEvenWithAllGates(byte mode)
    {
        // ADR-015 §5a: OBD II modes never go through raw channels, whatever the package or user says.
        var decision = UdsPolicy.Check(new UdsPolicyRequest
        {
            ServiceId = mode,
            PackageCapabilities = new[] { "obd" },
            RequiredCapability = "obd",
            AppPolicyAllowsStateChanging = true,
            HasSafetyWarning = true,
            UserConfirmed = true,
        });

        Assert.True(UdsPolicy.IsObdMode(mode));
        Assert.False(decision.Allowed);
        Assert.Equal(OemServiceSafetyClass.Unknown, decision.Classification);
        Assert.Contains("built-in OBD II", decision.Reason);
    }

    [Theory]
    [InlineData((byte)0x00)] [InlineData((byte)0x0B)] [InlineData((byte)0x10)] [InlineData((byte)0x22)]
    public void IsObdMode_OnlyCoversModes01To0A(byte serviceId)
    {
        Assert.False(UdsPolicy.IsObdMode(serviceId));
    }

    [Fact]
    public void Check_StateChanging_RefusedWhenAnyGateMissing()
    {
        var decision = UdsPolicy.Check(new UdsPolicyRequest { ServiceId = 0x14, RequiredCapability = "clear_dtc" });
        Assert.False(decision.Allowed);
        Assert.True(decision.RequiresConfirmation);
        Assert.Contains("capability", decision.Missing);
        Assert.Contains("app_policy", decision.Missing);
        Assert.Contains("safety_warning", decision.Missing);
        Assert.Contains("user_confirmation", decision.Missing);
    }

    [Fact]
    public void Check_StateChanging_AllowedWhenAllGatesPass()
    {
        var decision = UdsPolicy.Check(new UdsPolicyRequest
        {
            ServiceId = 0x14,
            RequiredCapability = "clear_dtc",
            PackageCapabilities = new[] { "read_dtc", "clear_dtc" },
            AppPolicyAllowsStateChanging = true,
            HasSafetyWarning = true,
            UserConfirmed = true,
        });
        Assert.True(decision.Allowed);
        Assert.True(decision.RequiresConfirmation);
        Assert.Empty(decision.Missing);
    }

    [Fact]
    public void Check_StateChanging_RefusedWhenCapabilityNotDeclared()
    {
        var decision = UdsPolicy.Check(new UdsPolicyRequest
        {
            ServiceId = 0x2E,
            RequiredCapability = "write_data",
            PackageCapabilities = new[] { "read_dtc" },
            AppPolicyAllowsStateChanging = true,
            HasSafetyWarning = true,
            UserConfirmed = true,
        });
        Assert.False(decision.Allowed);
        Assert.Equal(new[] { "capability" }, decision.Missing);
    }
}

public class UdsNrcTests
{
    [Theory]
    [InlineData(0x11, "serviceNotSupported")]
    [InlineData(0x22, "conditionsNotCorrect")]
    [InlineData(0x78, "requestCorrectlyReceivedResponsePending")]
    public void GetName_ReturnsStandardNames(byte nrc, string expected) => Assert.Equal(expected, UdsNrc.GetName(nrc));

    [Fact]
    public void GetName_Unknown_ReturnsNull() => Assert.Null(UdsNrc.GetName(0x99));
}

public class OemPackageJsonTests
{
    private static OemPackageManifest SampleManifest() => new()
    {
        FormatVersion = 1,
        Id = "allison.gen3",
        Name = "Allison Gen 3",
        Version = new SemanticVersion(0, 1, 0),
        EngineApiMin = new SemanticVersion(1, 0, 0),
        EngineApiMax = new SemanticVersion(1, 9, 0),
        Tier = 1,
        Match = new OemMatchRules
        {
            Makes = new[] { "Allison" },
            YearMin = 2000,
            Regions = new[] { VehicleRegion.HeavyDuty },
            Protocols = new[] { ProtocolType.J1939, ProtocolType.UDS },
        },
        Priority = 10,
        Capabilities = new[] { "read_dtc", "live_data" },
        Files = new[] { new OemFileEntry { Path = "dtcs.json", Sha256 = "abcd", SizeBytes = 123 } },
        Source = "NEXIQ VehicleData (dev-side import)",
        CoverageNote = "Addressing TODO: needs spec from manual",
    };

    [Fact]
    public void Manifest_UsesSnakeCaseKeys_AndSnakeCaseEnums()
    {
        var json = OemPackageJson.SerializeManifest(SampleManifest());
        Assert.Contains("\"engine_api_min\":\"1.0.0\"", json);
        Assert.Contains("\"engine_api_max\":\"1.9.0\"", json);
        Assert.Contains("\"coverage_note\"", json);
        Assert.Contains("\"heavy_duty\"", json);
        Assert.Contains("\"j1939\"", json);
        Assert.Contains("\"uds\"", json);
        Assert.Contains("\"tier\":1", json);
        Assert.DoesNotContain("\"engine_api\":", json);
    }

    [Fact]
    public void Manifest_RoundTripsFields()
    {
        var original = SampleManifest();
        var manifest = OemPackageJson.DeserializeManifest(OemPackageJson.SerializeManifest(original));
        Assert.NotNull(manifest);
        Assert.Equal(original.Id, manifest.Id);
        Assert.Equal(original.Name, manifest.Name);
        Assert.Equal(original.Version, manifest.Version);
        Assert.Equal(1, manifest.Tier);
        Assert.Equal(10, manifest.Priority);
        Assert.Equal(original.Capabilities, manifest.Capabilities);
        Assert.Equal(original.Match.Makes, manifest.Match.Makes);
        Assert.Equal(original.Match.Regions, manifest.Match.Regions);
        Assert.Equal(original.Match.Protocols, manifest.Match.Protocols);
        Assert.Equal(original.Files, manifest.Files);
        Assert.Equal(original.Source, manifest.Source);
        Assert.Equal(original.CoverageNote, manifest.CoverageNote);
        Assert.True(manifest.EngineApi.Contains(new SemanticVersion(1, 5, 0)));
    }

    [Fact]
    public void Ecus_RoundTrip_WithNullableAddressing()
    {
        var json = OemPackageJson.SerializeList(new[]
        {
            new OemEcu { Id = "TCM", Name = "Transmission Control Module", RequestId = 0x18DAF110, ResponseId = 0x18DA10F1, IsExtended = true, Protocols = new[] { ProtocolType.J1939 } },
            new OemEcu { Id = "UNKNOWN", Name = null, RequestId = null },
        });
        var ecus = OemPackageJson.DeserializeList<OemEcu>(json);
        Assert.Equal(2, ecus.Count);
        Assert.Equal("TCM", ecus[0].Id);
        Assert.Equal(0x18DAF110u, ecus[0].RequestId);
        Assert.True(ecus[0].IsExtended);
        Assert.Null(ecus[1].RequestId);
        Assert.Null(ecus[1].Name);
    }

    [Fact]
    public void Dtcs_RoundTrip_DisplayCodeAndNumericCode()
    {
        var json = OemPackageJson.SerializeList(new[]
        {
            new OemDtc { DisplayCode = "P0700", NumericCode = "1234", Description = "Transmission Control System (MIL Request)", Protocol = ProtocolType.OBD2 },
        });
        var dtcs = OemPackageJson.DeserializeList<OemDtc>(json);
        Assert.Single(dtcs);
        Assert.Equal("P0700", dtcs[0].DisplayCode);
        Assert.Equal("1234", dtcs[0].NumericCode);
        Assert.Equal(ProtocolType.OBD2, dtcs[0].Protocol);
    }

    [Fact]
    public void Pids_RoundTrip_DeclarativeScaling()
    {
        var json = OemPackageJson.SerializeList(new[]
        {
            new OemPid { Id = "trans_oil_temp", Name = "Transmission Oil Temperature", Unit = "C", ScalingKind = OemPidScaling.Linear, Scale = 0.1, Offset = -40 },
            new OemPid { Id = "gear", Name = "Selected Gear", ScalingKind = OemPidScaling.Enumeration, EnumValues = new[] { new OemPidEnumValue { Value = 0, Name = "Park" }, new OemPidEnumValue { Value = 1, Name = "Reverse" } } },
            new OemPid { Id = "flags", ScalingKind = OemPidScaling.Bitfield, Bits = new[] { new OemPidBit { Bit = 0, Name = "Lockup" } }, Unit = null },
        });
        var pids = OemPackageJson.DeserializeList<OemPid>(json);
        Assert.Equal(3, pids.Count);
        Assert.Equal(0.1, pids[0].Scale);
        Assert.Equal(OemPidScaling.Enumeration, pids[1].ScalingKind);
        Assert.Equal(2, pids[1].EnumValues.Count);
        Assert.Equal(OemPidScaling.Bitfield, pids[2].ScalingKind);
        Assert.Null(pids[2].Unit);
    }

    [Fact]
    public void Services_RoundTrip_ReadOnlyVsStateChanging()
    {
        var json = OemPackageJson.SerializeList(new[]
        {
            new OemServiceTemplate { Id = "clear_trans_dtc", Name = "Clear transmission DTCs", ServiceId = "uds.0x14", IsStateChanging = true, RequiredCapability = "clear_dtc", SafetyWarningRefs = new[] { "stored-pressure" } },
            new OemServiceTemplate { Id = "read_dtc", Name = "Read DTCs", ServiceId = "uds.0x19", IsStateChanging = false },
        });
        var services = OemPackageJson.DeserializeList<OemServiceTemplate>(json);
        Assert.Equal(2, services.Count);
        Assert.True(services[0].IsStateChanging);
        Assert.Equal("clear_dtc", services[0].RequiredCapability);
        Assert.False(services[1].IsStateChanging);
    }

    [Fact]
    public void Procedure_RoundTrips()
    {
        var procedure = new OemProcedure
        {
            Id = "allison-fluid-check",
            Name = "Fluid level check",
            Steps = new[] { "Park on level ground", "Check with engine idling — TODO: needs spec from manual" },
            SafetyWarningRefs = new[] { "hot-fluid" },
        };
        var parsed = OemPackageJson.DeserializeProcedure(OemPackageJson.SerializeProcedure(procedure));
        Assert.NotNull(parsed);
        Assert.Equal(procedure.Id, parsed.Id);
        Assert.Equal(procedure.Steps, parsed.Steps);
    }

    [Fact]
    public void Vehicles_RoundTrip()
    {
        var json = OemPackageJson.SerializeList(new[]
        {
            new OemVehicleEntry { Year = 2015, Make = "Freightliner", Model = "Cascadia", Region = VehicleRegion.HeavyDuty },
        });
        var vehicles = OemPackageJson.DeserializeList<OemVehicleEntry>(json);
        Assert.Single(vehicles);
        Assert.Equal("Cascadia", vehicles[0].Model);
        Assert.Equal(VehicleRegion.HeavyDuty, vehicles[0].Region);
    }
}

public class OemPackageKeysTests
{
    [Fact]
    public void DtcKey_CombinesPackageAndDisplayCode()
        => Assert.Equal("allison.gen3\u001FP0700", OemPackageKeys.DtcKey("allison.gen3", "P0700"));
}

public class HostProtocolOemTests
{
    [Fact]
    public void MinorVersion_IsBumpedButMajorUnchanged()
    {
        Assert.Equal(1, HostProtocol.Version);
        Assert.Equal(2, HostProtocol.MinorVersion);
    }

    [Fact]
    public void RawChannelCommands_AreNamed()
    {
        Assert.Equal("open-channel", HostCommands.OpenChannel);
        Assert.Equal("send-request", HostCommands.SendRequest);
        Assert.Equal("close-channel", HostCommands.CloseChannel);
    }

    [Fact]
    public void OpenChannelParams_HasAddressingShape()
    {
        var p = new OpenChannelParams { DeviceId = "device-1", Protocol = ProtocolType.UDS, RequestId = 0x7E0, IsExtended = false };
        Assert.Equal("device-1", p.DeviceId);
        Assert.Equal(ProtocolType.UDS, p.Protocol);
        Assert.Equal(0x7E0u, p.RequestId);
    }

    [Fact]
    public void SendRequestResult_CarriesBase64AndNegativeShape()
    {
        var result = new SendRequestResult { IsPositive = true, DataBase64 = "AAAA", Negative = null, IsSimulated = false };
        Assert.True(result.IsPositive);
        Assert.Equal("AAAA", result.DataBase64);
        Assert.Null(result.Negative);
    }
}
