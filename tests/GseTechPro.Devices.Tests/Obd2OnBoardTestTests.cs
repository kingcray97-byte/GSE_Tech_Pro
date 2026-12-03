using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols.Obd2;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>OBD-II service $08 (SAE J1979 / ISO 15031-5): request bytes, TID $00 support, accept/refuse.</summary>
public class Obd2OnBoardTestTests
{
    [Fact]
    public void BuildRequest_IsServiceTidAndFiveZeroBytes_OneCanFrame()
    {
        Assert.Equal(new byte[] { 0x08, 0x01, 0, 0, 0, 0, 0 }, Obd2OnBoardTest.BuildRequest(ObdOnBoardTestIds.EvapLeakTest));
    }

    [Fact]
    public void DecodeSupport_ReadsBitsMsbFirst_AndSkipsTheRangeFlag()
    {
        // A = 0x80 (TID $01), B = 0x01 (TID $10), D = 0x01 (TID $20 = "more supported", not a test).
        var report = Obd2OnBoardTest.DecodeSupport(
            new[] { ("ECU 7E8", new byte[] { 0x48, 0x00, 0x80, 0x01, 0x00, 0x01 }) }, isSimulated: false);

        var ecu = Assert.Single(report.Ecus);
        Assert.Equal("ECU 7E8", ecu.Ecu);
        Assert.Equal(new byte[] { 0x01, 0x10 }, ecu.TestIds);
    }

    [Fact]
    public void DecodeSupport_LeavesOutRefusalsAndOtherReplies()
    {
        var report = Obd2OnBoardTest.DecodeSupport(new[]
        {
            ("ECU 7E8", new byte[] { 0x7F, 0x08, 0x11 }),
            ("ECU 7E9", new byte[] { 0x41, 0x00, 0xBE, 0x1F, 0xA8, 0x13 }),
        }, isSimulated: false);

        Assert.Empty(report.Ecus);
    }

    [Fact]
    public void Evaluate_PositiveReply_IsAccepted()
    {
        var result = Obd2OnBoardTest.Evaluate(0x01, new[] { ("ECU 7E8", new byte[] { 0x48, 0x01, 0, 0, 0, 0, 0 }) }, isSimulated: false);

        Assert.True(result.Accepted);
        var reply = Assert.Single(result.Replies);
        Assert.True(reply.Accepted);
        Assert.Null(reply.NegativeResponseCode);
    }

    [Fact]
    public void Evaluate_ConditionsNotCorrect_IsRefused_WithManufacturerHint()
    {
        var result = Obd2OnBoardTest.Evaluate(0x01, new[] { ("ECU 7E8", new byte[] { 0x7F, 0x08, 0x22 }) }, isSimulated: false);

        Assert.False(result.Accepted);
        var reply = Assert.Single(result.Replies);
        Assert.Equal((byte)0x22, reply.NegativeResponseCode);
        Assert.Contains("7F 08 22", reply.Detail);
        Assert.Contains("manufacturer", reply.Detail);
    }

    [Fact]
    public void Evaluate_ResponsePendingAlone_IsNotAnAnswer()
    {
        var result = Obd2OnBoardTest.Evaluate(0x01, new[] { ("ECU 7E8", new byte[] { 0x7F, 0x08, 0x78 }) }, isSimulated: false);

        Assert.Empty(result.Replies);
        Assert.False(result.Accepted);
    }

    [Fact]
    public void Evaluate_ReplyForAnotherTid_IsIgnored()
    {
        var result = Obd2OnBoardTest.Evaluate(0x01, new[] { ("ECU 7E8", new byte[] { 0x48, 0x02, 0, 0, 0, 0, 0 }) }, isSimulated: false);

        Assert.Empty(result.Replies);
    }

    [Theory]
    [InlineData(false, ObdOnBoardTestIds.EvapLeakTest, HostErrorCodes.ConfirmationRequired)]
    [InlineData(true, (byte)0x05, HostErrorCodes.Unsupported)]
    [InlineData(true, ObdOnBoardTestIds.SupportedTests, HostErrorCodes.Unsupported)]
    public void Guard_RefusesUnconfirmedAndUnsupportedTests(bool confirmed, byte testId, string code)
    {
        var ex = Assert.Throws<HostIpcException>(() =>
            OnBoardTestGuard.RequireConfirmed(new OnBoardTestParams { TestId = testId, Confirmed = confirmed }));

        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task Simulator_SupportsEvapTest_AndAcceptsIt()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 1);
        await sim.ConnectAsync();

        var support = await sim.ReadOnBoardTestSupportAsync();
        var result = await sim.RunOnBoardTestAsync(new OnBoardTestParams { TestId = ObdOnBoardTestIds.EvapLeakTest, Confirmed = true });

        Assert.True(support!.IsSimulated);
        Assert.Equal(new byte[] { 0x01 }, Assert.Single(support.Ecus).TestIds);
        Assert.True(result.Accepted);
        Assert.True(result.IsSimulated);
    }

    [Fact]
    public async Task Simulator_RefusesUnconfirmedTest()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.OBD2, seed: 1);
        await sim.ConnectAsync();

        var ex = await Assert.ThrowsAsync<HostIpcException>(() =>
            sim.RunOnBoardTestAsync(new OnBoardTestParams { TestId = ObdOnBoardTestIds.EvapLeakTest }));

        Assert.Equal(HostErrorCodes.ConfirmationRequired, ex.Code);
    }

    [Fact]
    public async Task Simulator_NonObd_HasNoOnBoardTests()
    {
        var sim = new SimulatedDiagnosticAdapter(ProtocolType.J1939, seed: 1);
        await sim.ConnectAsync();

        Assert.Null(await sim.ReadOnBoardTestSupportAsync());
    }
}
