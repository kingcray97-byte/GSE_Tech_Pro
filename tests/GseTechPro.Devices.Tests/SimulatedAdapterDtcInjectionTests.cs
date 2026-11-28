using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.Simulator;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Tests that the high-level <see cref="SimulatedDiagnosticAdapter.ReadDTCsAsync"/> path can be
/// supplied with injected UDS-style display codes (e.g. the real Allison codes C1312/C1313) so that
/// package-level end-to-end tests can verify codec round-trips without touching real hardware.
/// </summary>
public class SimulatedAdapterDtcInjectionTests
{
    [Fact]
    public async Task ReadDTCsAsync_WithInjectedOBD2Dtcs_ReturnsDisplayCodes()
    {
        var injected = new[]
        {
            new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
            new SimulatedUdsDtc("C1313", UdsDtcStatus.PendingDtc),
        };

        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 12345, overrideObd2Dtcs: injected);
        try
        {
            await adapter.ConnectAsync();

            var dtcs = await adapter.ReadDTCsAsync();

            Assert.Equal(2, dtcs.Count);
            Assert.Contains(dtcs, d => d.Code == "C1312" && d.Status == DtcStatus.Active);
            Assert.Contains(dtcs, d => d.Code == "C1313" && d.Status == DtcStatus.Pending);
            Assert.All(dtcs, d => Assert.True(d.IsSimulated));
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }

    [Fact]
    public async Task ReadDTCsAsync_J1939_WithDemoDtcs_ReturnsDisplayCodesFlaggedSimulated()
    {
        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.J1939, seed: 12345, overrideObd2Dtcs: AllisonSimEcu.DemoDtcs);
        try
        {
            await adapter.ConnectAsync();

            var dtcs = await adapter.ReadDTCsAsync();

            Assert.Equal(AllisonSimEcu.DemoDtcs.Count, dtcs.Count);
            Assert.Contains(dtcs, d => d.Code == "C1312" && d.Status == DtcStatus.Active && d.Protocol == ProtocolType.J1939);
            Assert.Contains(dtcs, d => d.Code == "C1313" && d.Status == DtcStatus.Pending);
            Assert.Contains(dtcs, d => d.Code == "C1399" && d.Status == DtcStatus.Stored);
            Assert.All(dtcs, d => Assert.True(d.IsSimulated));
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }

    [Fact]
    public async Task ReadDTCsAsync_J1939_WithoutOverride_KeepsDefaultSpnFmiDtcs()
    {
        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.J1939, seed: 12345);
        await adapter.ConnectAsync();
        try
        {
            var dtcs = await adapter.ReadDTCsAsync();
            Assert.Contains(dtcs, d => d.Spn == 94 && d.Fmi == 3);
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }

    [Fact]
    public async Task ReadDTCsAsync_ClearWithInjectedOBD2Dtcs_RetainsStoredOnly()
    {
        // 0x20 = testFailedSinceLastClear, which maps to Stored in UdsDtcStatus.ToDtcStatus.
        const byte StoredStatus = 0x20;

        var injected = new[]
        {
            new SimulatedUdsDtc("C1312", UdsDtcStatus.ConfirmedDtc),
            new SimulatedUdsDtc("C1313", StoredStatus),
        };

        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 12345, overrideObd2Dtcs: injected);
        try
        {
            await adapter.ConnectAsync();
            await adapter.ClearDTCsAsync(new ClearDTCsParams { Confirmed = true });

            var dtcs = await adapter.ReadDTCsAsync();

            var dtc = Assert.Single(dtcs);
            Assert.Equal("C1313", dtc.Code);
            Assert.Equal(DtcStatus.Stored, dtc.Status);
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }

    [Fact]
    public async Task ReadDTCsAsync_WithoutInjection_ReturnsDefaultOBD2Dtcs()
    {
        var adapter = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 12345);
        try
        {
            await adapter.ConnectAsync();

            var dtcs = await adapter.ReadDTCsAsync();

            Assert.NotEmpty(dtcs);
            Assert.All(dtcs, d => Assert.True(d.IsSimulated));
            Assert.Contains(dtcs, d => d.Code == "P0230");
        }
        finally
        {
            await adapter.DisconnectAsync();
        }
    }
}
