using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using Xunit;

namespace GseTechPro.Devices.Tests;

/// <summary>
/// Host behavior with a real-hardware-style adapter (like J2534/RP1210): the provider returns it
/// unconnected, and it answers requests but never pushes live data. Before these fixes the host
/// never called ConnectAsync (every read failed "not connected") and streamed nothing.
/// </summary>
public class HostRealAdapterTests : IAsyncLifetime
{
    private readonly FakeRealAdapter _adapter = new();
    private readonly string _pipeName;
    private readonly string _token;
    private readonly HostServer _server;
    private readonly CancellationTokenSource _cts = new();
    private Task? _serverTask;

    private static readonly DeviceInfo Device = new()
    {
        Id = "j2534:fake",
        Name = "Fake J2534",
        Kind = "j2534",
        Protocols = new[] { ProtocolType.OBD2 },
        IsSimulated = false,
    };

    public HostRealAdapterTests()
    {
        (_pipeName, _token) = HostProcess.GenerateSessionIdentity();
        _server = new HostServer(_pipeName, _token, new FakeProvider(_adapter));
    }

    public Task InitializeAsync()
    {
        _serverTask = _server.RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        if (_serverTask is not null)
        {
            try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }
        _cts.Dispose();
    }

    [Fact]
    public async Task Connect_OpensTheRealAdapter_SoReadsWork()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);

        await adapter.ConnectAsync();
        var info = await adapter.GetVehicleInfoAsync();

        Assert.Equal(1, _adapter.ConnectCalls);
        Assert.Equal("1FTRX12W74NC11408", info.Vin);
    }

    [Fact]
    public async Task Connect_Failure_IsReported_AndAdapterReleased()
    {
        _adapter.FailConnect = true;
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => adapter.ConnectAsync());

        Assert.Contains("No OBD-II reply", ex.Message);
        Assert.Equal(1, _adapter.DisconnectCalls);
    }

    [Fact]
    public async Task Subscribe_PollsNonPushingAdapter_AndUnsubscribeStops()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);
        await adapter.ConnectAsync();

        var received = 0;
        adapter.LiveDataReceived += (_, _) => Interlocked.Increment(ref received);
        var streamId = await adapter.SubscribeLiveDataAsync(Array.Empty<string>(), 100);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref received) < 3 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.True(Volatile.Read(ref received) >= 3, $"expected streamed values, got {received}");

        await adapter.UnsubscribeLiveDataAsync(streamId);
        await Task.Delay(300); // let any in-flight poll finish
        var pollsAfterStop = _adapter.LiveReads;
        await Task.Delay(500);
        Assert.Equal(pollsAfterStop, _adapter.LiveReads);
    }

    [Fact]
    public async Task Readiness_CrossesTheHostPipe()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);
        await adapter.ConnectAsync();

        var report = await adapter.ReadReadinessAsync();

        Assert.NotNull(report);
        Assert.True(report!.MilOn);
        Assert.Equal(1, report.DtcCount);
        Assert.False(report.IsSimulated);
        var misfire = Assert.Single(report.Monitors, m => m.Name == "Misfire Monitor");
        Assert.True(misfire.IsComplete);
        Assert.Equal("ECU 7E8", misfire.Ecu);
    }

    [Fact]
    public async Task MonitorTests_CrossTheHostPipe()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);
        await adapter.ConnectAsync();

        var report = await adapter.ReadMonitorTestsAsync();

        var result = Assert.Single(report!.Results);
        Assert.Equal("mV", result.Unit);
        Assert.Equal((byte)0x01, result.MonitorId);
        Assert.True(result.Passed);
        Assert.True(report.IsCan);
        Assert.False(report.IsSimulated);
    }

    [Fact]
    public async Task OnBoardTest_SupportAndRun_CrossTheHostPipe()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);
        await adapter.ConnectAsync();

        var support = await adapter.ReadOnBoardTestSupportAsync();
        var result = await adapter.RunOnBoardTestAsync(new OnBoardTestParams { TestId = ObdOnBoardTestIds.EvapLeakTest, Confirmed = true, Technician = "T1" });

        var ecu = Assert.Single(support!.Ecus);
        Assert.Equal(new byte[] { 0x01 }, ecu.TestIds);
        Assert.True(result.Accepted);
        Assert.Equal("ECU 7E8", Assert.Single(result.Replies).Ecu);
        Assert.False(result.IsSimulated);
        Assert.Equal(1, _adapter.OnBoardTestRuns);
    }

    [Fact]
    public async Task OnBoardTest_UnconfirmedRawRequest_IsRefusedByHost_AndNeverReachesTheAdapter()
    {
        await using var connection = await HostConnection.ConnectAsync(_pipeName, _token);
        await using var adapter = new HostDiagnosticAdapter(connection, Device, ProtocolType.OBD2);
        await adapter.ConnectAsync();

        var noParams = await connection.SendAsync(HostCommands.RunOnBoardTest, null);
        var notConfirmed = await connection.SendAsync(HostCommands.RunOnBoardTest, new OnBoardTestParams { TestId = ObdOnBoardTestIds.EvapLeakTest });
        var otherTest = await connection.SendAsync(HostCommands.RunOnBoardTest, new OnBoardTestParams { TestId = 0x05, Confirmed = true });

        Assert.Equal(HostErrorCodes.ConfirmationRequired, noParams.Error!.Code);
        Assert.Equal(HostErrorCodes.ConfirmationRequired, notConfirmed.Error!.Code);
        Assert.Equal(HostErrorCodes.Unsupported, otherTest.Error!.Code);
        Assert.Equal(0, _adapter.OnBoardTestRuns);
    }

    private sealed class FakeProvider(FakeRealAdapter adapter) : IHostDeviceProvider
    {
        public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DeviceInfo>>(new[] { Device });

        public Task<IDiagnosticAdapter> ConnectAsync(string deviceId, ProtocolType? protocol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IDiagnosticAdapter>(adapter);
    }

    /// <summary>Starts unconnected, answers requests, never raises LiveDataReceived.</summary>
    private sealed class FakeRealAdapter : IDiagnosticAdapter
    {
        private int _liveReads;

        public bool FailConnect { get; set; }
        public int ConnectCalls { get; private set; }
        public int DisconnectCalls { get; private set; }
        public int LiveReads => Volatile.Read(ref _liveReads);

        public string Name => "Fake J2534";
        public bool IsConnected { get; private set; }
        public bool IsSimulated => false;
        public IReadOnlyList<ProtocolType> SupportedProtocols => new[] { ProtocolType.OBD2 };

#pragma warning disable CS0067
        public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            if (FailConnect)
                throw new HostIpcException(HostErrorCodes.DeviceError, "No OBD-II reply on CAN, J1850 PWM or J1850 VPW.");
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            DisconnectCalls++;
            IsConnected = false;
            return Task.CompletedTask;
        }

        private void RequireConnected()
        {
            if (!IsConnected)
                throw new InvalidOperationException("Not connected to a J2534 device.");
        }

        public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default)
        {
            RequireConnected();
            return Task.FromResult(new VehicleInfo { Vin = "1FTRX12W74NC11408", Protocol = ProtocolType.OBD2 });
        }

        public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default)
        {
            RequireConnected();
            Interlocked.Increment(ref _liveReads);
            return Task.FromResult<IReadOnlyList<PidValue>>(new[]
            {
                new PidValue { Name = "Engine RPM", Value = 700, Unit = "rpm", IsSimulated = false },
            });
        }

        public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DtcReadout>>(Array.Empty<DtcReadout>());

        public Task<ReadinessReport?> ReadReadinessAsync(CancellationToken cancellationToken = default)
        {
            RequireConnected();
            return Task.FromResult(GseTechPro.Devices.Protocols.Obd2.Obd2Readiness.BuildReport(
                new[] { ("ECU 7E8", new byte[] { 0x41, 0x01, 0x81, 0x07, 0xE5, 0x00 }) }, isSimulated: false));
        }

        public Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public int OnBoardTestRuns;

        public Task<MonitorTestReport?> ReadMonitorTestsAsync(CancellationToken cancellationToken = default)
        {
            RequireConnected();
            return Task.FromResult<MonitorTestReport?>(new MonitorTestReport
            {
                IsCan = true,
                Results = GseTechPro.Devices.Protocols.Obd2.Obd2MonitorTests.DecodeCan(
                    "ECU 7E8", new byte[] { 0x46, 0x01, 0x01, 0x0A, 0x0E, 0x6A, 0x0C, 0xD0, 0x10, 0x04 }),
            });
        }

        public Task<OnBoardTestSupportReport?> ReadOnBoardTestSupportAsync(CancellationToken cancellationToken = default)
        {
            RequireConnected();
            return Task.FromResult<OnBoardTestSupportReport?>(GseTechPro.Devices.Protocols.Obd2.Obd2OnBoardTest.DecodeSupport(
                new[] { ("ECU 7E8", new byte[] { 0x48, 0x00, 0x80, 0x00, 0x00, 0x00 }) }, isSimulated: false));
        }

        public Task<OnBoardTestResult> RunOnBoardTestAsync(OnBoardTestParams request, CancellationToken cancellationToken = default)
        {
            RequireConnected();
            Interlocked.Increment(ref OnBoardTestRuns);
            return Task.FromResult(GseTechPro.Devices.Protocols.Obd2.Obd2OnBoardTest.Evaluate(
                request.TestId, new[] { ("ECU 7E8", new byte[] { 0x48, request.TestId, 0, 0, 0, 0, 0 }) }, isSimulated: false));
        }

        public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<FreezeFrameData?>(null);
    }
}
