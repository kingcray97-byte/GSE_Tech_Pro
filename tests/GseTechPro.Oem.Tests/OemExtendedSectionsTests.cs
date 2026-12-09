using GseTechPro.Core.Contracts;
using Xunit;

namespace GseTechPro.Oem.Tests;

/// <summary>Format-2 sections (ADR-015 §11): topology, coding, actuators, resets. All values are fake placeholders.</summary>
public class OemExtendedSectionsTests
{
    private static OemPackageLoader NewLoader() => new(PackageBuilder.Engine);

    private static OemValidationReport Validate(PackageBuilder b)
    {
        using var dir = new TempDir();
        return NewLoader().ValidateDetailed(b.BuildZip(dir.File("p.gseoem")));
    }

    private static void AssertError(OemValidationReport report, string fragment)
    {
        Assert.False(report.Result.IsValid, "expected the package to be rejected");
        Assert.Contains(report.Result.Errors, e => e.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    private static PackageBuilder V2()
    {
        var b = PackageBuilder.Default();
        b.FormatVersion = 2;
        b.Capabilities.AddRange(new[] { "ecu_coding", "actuator_test", "reset_services" });
        return b;
    }

    private static PackageBuilder Put<T>(PackageBuilder b, string file, params T[] items) =>
        b.Put(file, OemPackageJson.SerializeList(items));

    private static OemNetwork Network(params OemNetworkNode[] nodes) => new()
    {
        Id = "fake-can", Name = "Fake CAN", Kind = "can", Transport = "FAKE_TP", Bitrate = 500000,
        Nodes = nodes, Confidence = OemConfidence.Derived, Source = "fake",
    };

    private static OemCodingDefinition Coding(int? did = 0x0600) => new()
    {
        Id = "fake-coding", EcuId = "ecu-a", Name = "Fake long coding", Kind = "long_coding", Did = did, LengthBytes = 2,
        Fields = new[] { new OemCodingField { Name = "Fake option", ByteIndex = 1, BitOffset = 7, BitLength = 1 } },
        SafetyWarningRefs = new[] { "warn-1" },
    };

    private static OemActuatorTest Actuator() => new()
    {
        Id = "fake-io", EcuId = "ecu-a", Name = "Fake lamp test", Method = "io_control", Did = 0x0100,
        ControlOptions = new[] { "short_term_adjustment", "return_control_to_ecu" }, MaxDurationSeconds = 10,
        SafetyWarningRefs = new[] { "warn-1" },
    };

    private static OemResetService Reset() => new()
    {
        Id = "fake-reset", EcuId = "ecu-a", Name = "Fake ECU reset", Purpose = "ecu_reset", Method = "ecu_reset",
        ResetType = 0x01, SafetyWarningRefs = new[] { "warn-1" },
    };

    [Fact]
    public void FormatOnePackage_StillValid_WithEmptySections()
    {
        using var dir = new TempDir();
        var opened = NewLoader().Open(PackageBuilder.Default().BuildZip(dir.File("p.gseoem")));
        Assert.Empty(opened.Networks);
        Assert.Empty(opened.Codings);
        Assert.Empty(opened.Actuators);
        Assert.Empty(opened.Resets);
    }

    [Fact]
    public void FormatTwo_AllSections_AreLoaded()
    {
        var b = V2();
        Put(b, "topology.json", Network(new OemNetworkNode { EcuId = "ecu-a", RequestId = 0x7E0, ResponseId = 0x7E8, DiagAddress = 0x01 }));
        Put(b, "coding.json", Coding());
        Put(b, "actuators.json", Actuator());
        Put(b, "resets.json", Reset());

        using var dir = new TempDir();
        var path = b.BuildZip(dir.File("p.gseoem"));
        var report = NewLoader().ValidateDetailed(path);
        Assert.True(report.Result.IsValid, string.Join("; ", report.Result.Errors));

        var opened = NewLoader().Open(path);
        var node = Assert.Single(Assert.Single(opened.Networks).Nodes);
        Assert.Equal(0x7E8u, node.ResponseId);
        Assert.Equal("Fake option", Assert.Single(Assert.Single(opened.Codings).Fields).Name);
        Assert.Equal(0x0100, Assert.Single(opened.Actuators).Did);
        Assert.Equal(0x01, Assert.Single(opened.Resets).ResetType);
    }

    [Fact]
    public void ExtendedFile_InFormatOnePackage_IsRejected()
    {
        var b = PackageBuilder.Default();
        Put(b, "topology.json", Network());
        AssertError(Validate(b), "needs format_version 2");
    }

    [Fact]
    public void FormatThree_IsRejected()
    {
        var b = V2();
        b.FormatVersion = 3;
        AssertError(Validate(b), "format_version 3 is not supported");
    }

    [Fact]
    public void TopologyNode_UnknownEcu_IsRejected()
    {
        var b = V2();
        Put(b, "topology.json", Network(new OemNetworkNode { EcuId = "ecu-missing" }));
        AssertError(Validate(b), "unknown ECU id 'ecu-missing'");
    }

    [Fact]
    public void Topology_UnknownKindOrConfidence_IsRejected()
    {
        var b = V2();
        Put(b, "topology.json", Network() with { Kind = "pigeon", Confidence = "guess" });
        var report = Validate(b);
        AssertError(report, "unknown kind 'pigeon'");
        AssertError(report, "unknown confidence 'guess'");
    }

    [Fact]
    public void Coding_WithoutCapability_IsRejected()
    {
        var b = PackageBuilder.Default();
        b.FormatVersion = 2;
        Put(b, "coding.json", Coding());
        AssertError(Validate(b), "does not declare");
    }

    [Fact]
    public void Coding_WithoutSafetyWarning_IsRejected()
    {
        var b = V2();
        Put(b, "coding.json", Coding() with { SafetyWarningRefs = Array.Empty<string>() });
        AssertError(Validate(b), "safety_warning_refs");
    }

    [Fact]
    public void CodingField_OutsideValue_IsRejected()
    {
        var b = V2();
        Put(b, "coding.json", Coding() with
        {
            Fields = new[] { new OemCodingField { Name = "Too far", ByteIndex = 2, BitOffset = 0, BitLength = 1 } },
        });
        AssertError(Validate(b), "outside the 2-byte value");
    }

    [Fact]
    public void Coding_WithoutDid_IsDocumentationOnly_Warning()
    {
        var b = V2();
        Put(b, "coding.json", Coding(did: null));
        var report = Validate(b);
        Assert.True(report.Result.IsValid, string.Join("; ", report.Result.Errors));
        Assert.Contains(report.Warnings, w => w.Contains("documentation only", StringComparison.Ordinal));
    }

    [Fact]
    public void Actuator_IoControlWithRoutineId_IsRejected()
    {
        var b = V2();
        Put(b, "actuators.json", Actuator() with { RoutineId = 0x0203 });
        AssertError(Validate(b), "must not set routine_id");
    }

    [Fact]
    public void Actuator_UnknownControlOption_IsRejected()
    {
        var b = V2();
        Put(b, "actuators.json", Actuator() with { ControlOptions = new[] { "forever" } });
        AssertError(Validate(b), "unknown control option 'forever'");
    }

    [Fact]
    public void Reset_EcuResetWithoutEcu_IsRejected()
    {
        var b = V2();
        Put(b, "resets.json", Reset() with { EcuId = null });
        AssertError(Validate(b), "needs an ecu_id");
    }

    [Fact]
    public void Reset_UnknownProcedure_IsRejected()
    {
        var b = V2();
        Put(b, "resets.json", Reset() with { Method = "procedure", ResetType = null, ProcedureId = "no-such-procedure" });
        AssertError(Validate(b), "no procedures/no-such-procedure.json");
    }

    [Fact]
    public void Reset_BadDataHex_IsRejected()
    {
        var b = V2();
        Put(b, "resets.json", Reset() with { Method = "did_write", ResetType = null, Did = 0x0101, DataHex = "zz" });
        AssertError(Validate(b), "data_hex");
    }

    [Fact]
    public void PythonBuiltFixture_Loads()
    {
        // tools/oem-packager builds this from templates/extended/_example (tests/test_automotive.py keeps it current).
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "example-format2.gseoem");
        var report = NewLoader().ValidateDetailed(path);
        Assert.True(report.Result.IsValid, string.Join("; ", report.Result.Errors));
        Assert.Equal(2, report.Result.Manifest!.FormatVersion);

        var opened = NewLoader().Open(path);
        Assert.Equal(2, opened.Networks.Count);
        Assert.Equal("example-gw", opened.Networks[0].GatewayEcuId);
        Assert.Equal(2, Assert.Single(opened.Codings).Fields.Count);
        Assert.Equal(2, opened.Actuators.Count);
        Assert.Equal(2, opened.Resets.Count);
        Assert.Contains(report.Warnings, w => w.Contains("documentation only", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateIds_InSection_AreRejected()
    {
        var b = V2();
        Put(b, "actuators.json", Actuator(), Actuator());
        AssertError(Validate(b), "duplicate actuator test id 'fake-io'");
    }

    private static OemCanMessage Message() => new()
    {
        Id = "fake-msg", Name = "FAKE_STATUS", CanId = 0x123, LengthBytes = 8, CycleTimeMs = 100,
        TransmitterEcuId = "ecu-a", Confidence = OemConfidence.Observed, Source = "fake",
        Signals = new[]
        {
            new OemCanSignal { Name = "FakeSpeed", StartBit = 0, BitLength = 16, Scale = 0.01, Unit = "km/h" },
            new OemCanSignal
            {
                Name = "FakeGear", StartBit = 23, BitLength = 4, ByteOrder = OemByteOrders.BigEndian,
                EnumValues = new[] { new OemPidEnumValue { Value = 1, Name = "Fake 1" } },
            },
        },
    };

    [Fact]
    public void Signals_AreLoaded()
    {
        var b = V2();
        Put(b, "signals.json", Message());
        using var dir = new TempDir();
        var path = b.BuildZip(dir.File("p.gseoem"));
        var report = NewLoader().ValidateDetailed(path);
        Assert.True(report.Result.IsValid, string.Join("; ", report.Result.Errors));
        var message = Assert.Single(NewLoader().Open(path).Signals);
        Assert.Equal(0x123u, message.CanId);
        Assert.Equal(0.01, message.Signals[0].Scale);
        Assert.Equal(OemByteOrders.BigEndian, message.Signals[1].ByteOrder);
    }

    [Fact]
    public void Signals_InFormatOnePackage_AreRejected()
    {
        var b = PackageBuilder.Default();
        Put(b, "signals.json", Message());
        AssertError(Validate(b), "needs format_version 2");
    }

    [Fact]
    public void Signal_StandardIdTooLarge_IsRejected()
    {
        var b = V2();
        Put(b, "signals.json", Message() with { CanId = 0x800 });
        AssertError(Validate(b), "11-bit identifier");
    }

    [Fact]
    public void Signal_OutsidePayload_IsRejected()
    {
        var b = V2();
        Put(b, "signals.json", Message() with
        {
            LengthBytes = 2, Signals = new[] { new OemCanSignal { Name = "FakeWide", StartBit = 8, BitLength = 16 } },
        });
        AssertError(Validate(b), "outside the 2-byte payload");
    }

    [Fact]
    public void Signal_UnknownNetworkOrByteOrder_IsRejected()
    {
        var b = V2();
        Put(b, "signals.json", Message() with
        {
            NetworkId = "fake-missing", Signals = new[] { new OemCanSignal { Name = "FakeX", ByteOrder = "middle" } },
        });
        var report = Validate(b);
        AssertError(report, "network_id 'fake-missing'");
        AssertError(report, "unknown byte_order 'middle'");
    }

    [Fact]
    public void PidRequestFields_AreLoaded_AndChecked()
    {
        var good = new OemPid
        {
            Id = "fake-pid", Name = "Fake temp", Unit = "C", Scale = 1, Offset = -40, EcuId = "ecu-a", Service = 0x22,
            Identifier = 0xF40D, ByteOffset = 0, BitLength = 8, IsSigned = false, ByteOrder = OemByteOrders.BigEndian,
        };
        var b = PackageBuilder.Default();
        b.SetPids(good);
        using var dir = new TempDir();
        var path = b.BuildZip(dir.File("p.gseoem"));
        var report = NewLoader().ValidateDetailed(path);
        Assert.True(report.Result.IsValid, string.Join("; ", report.Result.Errors));
        var pid = Assert.Single(NewLoader().Open(path).Pids);
        Assert.Equal(0xF40D, pid.Identifier);
        Assert.Equal("ecu-a", pid.EcuId);

        var bad = PackageBuilder.Default();
        bad.SetPids(good with { EcuId = "ecu-missing", Service = 0x100, BitLength = 0, ByteOrder = "middle" });
        var badReport = Validate(bad);
        AssertError(badReport, "unknown ECU id 'ecu-missing'");
        AssertError(badReport, "service must be");
        AssertError(badReport, "bit_length must be");
        AssertError(badReport, "unknown byte_order");
    }
}
