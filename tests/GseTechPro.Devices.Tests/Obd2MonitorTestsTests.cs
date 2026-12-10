using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>OBD-II service $06 (SAE J1979 / ISO 15031-5): support bitmaps, CAN records, legacy TID/CID, read sequence.</summary>
public class Obd2MonitorTestsTests
{
    [Fact]
    public void DecodeSupport_ReadsBitsMsbFirst_IncludingTheNextRangeFlag()
    {
        var ids = Obd2MonitorTests.DecodeSupport(new byte[] { 0x46, 0x00, 0x80, 0x00, 0x00, 0x01 }, 0x00);

        Assert.Equal(new byte[] { 0x01, 0x20 }, ids);
    }

    [Fact]
    public void DecodeSupport_WrongRangeOrService_IsNull()
    {
        Assert.Null(Obd2MonitorTests.DecodeSupport(new byte[] { 0x46, 0x20, 0x80, 0, 0, 0 }, 0x00));
        Assert.Null(Obd2MonitorTests.DecodeSupport(new byte[] { 0x7F, 0x06, 0x12 }, 0x00));
    }

    [Fact]
    public void DecodeCan_ScalesMillivolts_AndPassesWithinLimits()
    {
        // MID $01 TID $01 UASID $0A (0.122 mV): value 3690, min 3280, max 4100.
        var result = Assert.Single(Obd2MonitorTests.DecodeCan("ECU 7E8",
            new byte[] { 0x46, 0x01, 0x01, 0x0A, 0x0E, 0x6A, 0x0C, 0xD0, 0x10, 0x04 }));

        Assert.Equal((byte)0x01, result.MonitorId);
        Assert.Equal("O2 Sensor Bank 1 Sensor 1", result.MonitorName);
        Assert.Equal("Rich to lean sensor threshold voltage (constant)", result.TestName);
        Assert.Equal(3690 * 0.122, result.Value, 6);
        Assert.Equal(3280 * 0.122, result.Min!.Value, 6);
        Assert.Equal(4100 * 0.122, result.Max!.Value, 6);
        Assert.Equal("mV", result.Unit);
        Assert.True(result.IsScaled);
        Assert.True(result.Passed);
    }

    [Fact]
    public void DecodeCan_SeveralRecords_OneOutsideLimits_Fails()
    {
        var results = Obd2MonitorTests.DecodeCan("ECU 7E8", new byte[]
        {
            0x46,
            0x01, 0x01, 0x0A, 0x0E, 0x6A, 0x0C, 0xD0, 0x10, 0x04,
            0x01, 0x05, 0x10, 0x00, 0x78, 0x00, 0x00, 0x00, 0x64,
        });

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Passed);
        Assert.False(results[1].Passed);
        Assert.Equal("ms", results[1].Unit);
    }

    [Fact]
    public void DecodeCan_SignedScaling_ComparesSignedValues()
    {
        // UASID $8C (signed 0.01 V): value -1.00 V (0xFF9C), min -2.00 V (0xFF38), max 0.50 V (0x0032).
        var result = Assert.Single(Obd2MonitorTests.DecodeCan("ECU 7E8",
            new byte[] { 0x46, 0x02, 0x81, 0x8C, 0xFF, 0x9C, 0xFF, 0x38, 0x00, 0x32 }));

        Assert.Equal(-1.0, result.Value, 6);
        Assert.Equal(-2.0, result.Min!.Value, 6);
        Assert.True(result.Passed);
        Assert.Equal("Manufacturer test $81", result.TestName);
    }

    [Fact]
    public void DecodeCan_TemperatureOffset_IsApplied()
    {
        // UASID $16: 0.1 °C per bit, offset -40 °C. 900 → 50.0 °C.
        var result = Assert.Single(Obd2MonitorTests.DecodeCan("ECU 7E8",
            new byte[] { 0x46, 0x21, 0x80, 0x16, 0x03, 0x84, 0x00, 0x00, 0xFF, 0xFF }));

        Assert.Equal(50.0, result.Value, 6);
        Assert.Equal("°C", result.Unit);
    }

    [Fact]
    public void DecodeCan_UnknownScaling_IsShownRaw()
    {
        var result = Assert.Single(Obd2MonitorTests.DecodeCan("ECU 7E8",
            new byte[] { 0x46, 0xE5, 0x90, 0x7A, 0x00, 0x10, 0x00, 0x00, 0x00, 0x20 }));

        Assert.False(result.IsScaled);
        Assert.Equal("", result.Unit);
        Assert.Equal(16, result.Value);
        Assert.Equal("Manufacturer specific (MID $E5)", result.MonitorName);
    }

    [Theory]
    [InlineData(0x80, 0x00, 0x30, true)]  // CID bit 7 set: limit is a minimum, 0x40 >= 0x30 passes
    [InlineData(0x80, 0x00, 0x50, false)] // below the minimum fails
    [InlineData(0x01, 0x00, 0x50, true)]  // CID bit 7 clear: limit is a maximum, 0x40 <= 0x50 passes
    [InlineData(0x01, 0x00, 0x30, false)] // above the maximum fails
    public void DecodeLegacy_CidBit7PicksMinOrMax(byte cid, byte limitHi, byte limitLo, bool passes)
    {
        var result = Obd2MonitorTests.DecodeLegacy("ECU $10", new byte[] { 0x46, 0x01, cid, 0x00, 0x40, limitHi, limitLo })!;

        Assert.Equal(passes, result.Passed);
        Assert.Equal((cid & 0x80) != 0, result.Min is not null);
        Assert.Equal((cid & 0x80) == 0, result.Max is not null);
        Assert.Equal((byte)(cid & 0x7F), result.ComponentId);
        Assert.False(result.IsScaled);
    }

    [Fact]
    public async Task ReadAsync_FollowsRangeFlags_AndAsksOnlySupportedIds()
    {
        var asked = new List<byte>();
        var replies = new Dictionary<byte, byte[]>
        {
            [0x00] = new byte[] { 0x46, 0x00, 0x80, 0x00, 0x00, 0x01 },
            [0x20] = new byte[] { 0x46, 0x20, 0x80, 0x00, 0x00, 0x00 },
            [0x01] = new byte[] { 0x46, 0x01, 0x01, 0x0A, 0x0E, 0x6A, 0x0C, 0xD0, 0x10, 0x04 },
            [0x21] = new byte[] { 0x46, 0x21, 0x80, 0x24, 0x00, 0x0C, 0x00, 0x00, 0x00, 0x32 },
        };

        var report = await Obd2MonitorTests.ReadAsync((request, _) =>
        {
            asked.Add(request[1]);
            return Task.FromResult<IReadOnlyList<(string, byte[])>>(
                replies.TryGetValue(request[1], out var r) ? new[] { ("ECU 7E8", r) } : Array.Empty<(string, byte[])>());
        }, isCan: true, isSimulated: false, CancellationToken.None);

        Assert.Equal(new byte[] { 0x00, 0x20, 0x01, 0x21 }, asked);
        Assert.Equal(2, report.Results.Count);
        Assert.Equal("Catalyst Bank 1", report.Results[1].MonitorName);
        Assert.True(report.IsCan);
    }

    [Fact]
    public async Task ReadAsync_NoAnswer_IsAnEmptyReport()
    {
        var report = await Obd2MonitorTests.ReadAsync((_, _) =>
            Task.FromResult<IReadOnlyList<(string, byte[])>>(Array.Empty<(string, byte[])>()),
            isCan: true, isSimulated: false, CancellationToken.None);

        Assert.Empty(report.Results);
    }

    [Fact]
    public async Task Simulator_ReportsBadgedResults_WithOneFailure()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 1);
        await sim.ConnectAsync();

        var report = (await sim.ReadMonitorTestsAsync())!;

        Assert.True(report.IsSimulated);
        Assert.Equal(3, report.Results.Count);
        Assert.Single(report.Results, r => !r.Passed);
    }

    [Fact]
    public async Task Simulator_NonObd_HasNoMonitorTests()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.J1939, seed: 1);
        await sim.ConnectAsync();

        Assert.Null(await sim.ReadMonitorTestsAsync());
    }

    [Fact]
    public void UnitScalings_EveryEntryCitesASource_AndReservedIdsAreAbsent()
    {
        Assert.All(Obd2MonitorTests.UnitScalings, kv =>
        {
            Assert.False(string.IsNullOrWhiteSpace(kv.Value.Source));
            Assert.Equal(kv.Key >= 0x80, kv.Value.Signed); // ISO 15031-5:2006 Annex E: $01-$7F unsigned, $80-$FE signed
        });
        Assert.False(Obd2MonitorTests.UnitScalings.ContainsKey(0x00));
        Assert.False(Obd2MonitorTests.UnitScalings.ContainsKey(0xFF));
        Assert.False(Obd2MonitorTests.UnitScalings.ContainsKey(0x2E)); // true/false, shown raw
        Assert.StartsWith("ISO 15031-5:2006 Annex E Table E.22", Obd2MonitorTests.UnitScalings[0x16].Source);
    }

    [Theory]
    [InlineData(0x85, "Boost Pressure Control Bank 1")]
    [InlineData(0x86, "Boost Pressure Control Bank 2")]
    [InlineData(0x87, "Monitor $87 (reserved in SAE J1979 2006)")]
    [InlineData(0xB2, "Monitor $B2 (reserved in SAE J1979 2006)")]
    [InlineData(0xE1, "Manufacturer specific (MID $E1)")]
    [InlineData(0xAD, "Misfire Cylinder 12")]
    public void MonitorName_FollowsJ1979Table(byte mid, string expected)
        => Assert.Equal(expected, Obd2MonitorTests.MonitorName(mid));

    [Theory]
    [InlineData(0x0B, "Misfire counts, EWMA of last ten driving cycles")]
    [InlineData(0x0D, "Reserved test $0D")]
    [InlineData(0xFE, "Manufacturer test $FE")]
    [InlineData(0xFF, "Reserved test $FF")]
    public void TestName_FollowsIsoTable161(byte tid, string expected)
        => Assert.Equal(expected, Obd2MonitorTests.TestName(tid));
}
