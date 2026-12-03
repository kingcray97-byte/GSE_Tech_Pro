using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// OBD-II readiness, service $01 PID $01, bit layout per SAE J1979 / ISO 15031-5.
/// </summary>
public class Obd2ReadinessTests
{
    [Fact]
    public void AudiA4Reply_AllSupportedMonitorsComplete_MilOnOneDtc()
    {
        // Read from a 2009 Audi A4 (ECM 7E8) on 2026-12-02: 41 01 81 07 E5 00.
        var r = Obd2Readiness.Decode(new byte[] { 0x41, 0x01, 0x81, 0x07, 0xE5, 0x00 }, "ECU 7E8");

        Assert.NotNull(r);
        Assert.True(r!.MilOn);
        Assert.Equal(1, r.DtcCount);
        Assert.False(r.CompressionIgnition);
        Assert.Equal(
            new[]
            {
                "Misfire Monitor", "Fuel System Monitor", "Comprehensive Component Monitor",
                "Catalyst Monitor", "Evaporative System Monitor", "Oxygen Sensor Monitor",
                "Oxygen Sensor Heater Monitor", "EGR / VVT System Monitor",
            },
            r.Monitors.Select(m => m.Name));
        Assert.All(r.Monitors, m => Assert.True(m.IsComplete));
        Assert.Equal(3, r.Monitors.Count(m => m.IsContinuous));
    }

    [Fact]
    public void IncompleteBits_MarkOnlyThoseMonitors()
    {
        // B: misfire+fuel+CCM supported, fuel incomplete (bit 5). C: catalyst+evap, D: evap incomplete.
        var r = Obd2Readiness.Decode(new byte[] { 0x41, 0x01, 0x00, 0x27, 0x05, 0x04 }, "ECU 7E8")!;

        Assert.False(r.MilOn);
        Assert.Equal(0, r.DtcCount);
        Assert.False(r.Monitors.Single(m => m.Name == "Fuel System Monitor").IsComplete);
        Assert.True(r.Monitors.Single(m => m.Name == "Misfire Monitor").IsComplete);
        Assert.True(r.Monitors.Single(m => m.Name == "Catalyst Monitor").IsComplete);
        Assert.False(r.Monitors.Single(m => m.Name == "Evaporative System Monitor").IsComplete);
    }

    [Fact]
    public void CompressionIgnition_UsesDieselMonitorNames_AndSkipsReservedBits()
    {
        // B bit 3 = compression ignition; C = all bits set, including the reserved 2 and 4.
        var r = Obd2Readiness.Decode(new byte[] { 0x41, 0x01, 0x00, 0x0F, 0xFF, 0x00 }, "ECU 7E8")!;

        Assert.True(r.CompressionIgnition);
        var names = r.Monitors.Where(m => !m.IsContinuous).Select(m => m.Name).ToList();
        Assert.Equal(6, names.Count);
        Assert.Contains("PM Filter Monitor", names);
        Assert.Contains("Boost Pressure System Monitor", names);
        Assert.DoesNotContain("Catalyst Monitor", names);
    }

    [Fact]
    public void UnsupportedMonitors_AreNotReported()
    {
        // TCM 7E9 on the A4 answered 41 01 00 04 00 00: only its comprehensive component monitor.
        var r = Obd2Readiness.Decode(new byte[] { 0x41, 0x01, 0x00, 0x04, 0x00, 0x00 }, "ECU 7E9")!;

        var only = Assert.Single(r.Monitors);
        Assert.Equal("Comprehensive Component Monitor", only.Name);
    }

    [Theory]
    [InlineData(new byte[] { 0x41, 0x00, 0xBE, 0x1F, 0xA8, 0x13 })] // PID $00, not $01
    [InlineData(new byte[] { 0x7F, 0x01, 0x12 })]                   // negative response
    [InlineData(new byte[] { 0x41, 0x01, 0x81, 0x07 })]             // too short
    public void NonReadinessPayloads_AreIgnored(byte[] payload)
    {
        Assert.Null(Obd2Readiness.Decode(payload, "ECU 7E8"));
        Assert.Null(Obd2Readiness.BuildReport(new[] { ("ECU 7E8", payload) }, isSimulated: false));
    }

    [Fact]
    public void BuildReport_CombinesEcus()
    {
        var report = Obd2Readiness.BuildReport(new[]
        {
            ("ECU 7E8", new byte[] { 0x41, 0x01, 0x81, 0x07, 0xE5, 0x00 }),
            ("ECU 7E9", new byte[] { 0x41, 0x01, 0x00, 0x04, 0x00, 0x00 }),
        }, isSimulated: false)!;

        Assert.True(report.MilOn);
        Assert.Equal(1, report.DtcCount);
        Assert.Equal(9, report.Monitors.Count);
        Assert.Contains(report.Monitors, m => m.Ecu == "ECU 7E9");
    }

    [Fact]
    public async Task Simulator_ReportsReadiness_MarkedSimulated_AndClearResetsMonitors()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 42);
        await sim.ConnectAsync();

        var before = (await sim.ReadReadinessAsync())!;
        Assert.True(before.IsSimulated);
        Assert.False(before.Monitors.Single(m => m.Name == "Evaporative System Monitor").IsComplete);
        Assert.True(before.Monitors.Single(m => m.Name == "Catalyst Monitor").IsComplete);

        await sim.ClearDTCsAsync(new GseTechPro.Core.Contracts.ClearDTCsParams { Confirmed = true });
        var after = (await sim.ReadReadinessAsync())!;
        Assert.All(after.Monitors.Where(m => !m.IsContinuous), m => Assert.False(m.IsComplete));
    }

    [Fact]
    public async Task Simulator_J1939_HasNoObdReadiness()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.J1939, seed: 42);
        await sim.ConnectAsync();
        Assert.Null(await sim.ReadReadinessAsync());
    }
}
