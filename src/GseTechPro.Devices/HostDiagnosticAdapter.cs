using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Writes;

namespace GseTechPro.Devices;

/// <summary>
/// <see cref="IDiagnosticAdapter"/> whose commands are marshaled over the named pipe to the 32-bit
/// device host. Each <see cref="IDiagnosticAdapter"/> method becomes a <c>HostCommands</c> request;
/// responses are translated back to the Core DTOs, and incoming JSON <c>stream</c> frames are raised
/// as <see cref="LiveDataReceived"/>.
///
/// Unlike the in-process simulator (which streams automatically once connected), live-data streaming
/// over the pipe must be started with <see cref="SubscribeLiveDataAsync"/> and stopped with
/// <see cref="UnsubscribeLiveDataAsync"/>.
///
/// The <see cref="IRawDiagnosticChannel"/> implementation is read-only by construction: it has no
/// enable knob. State-changing and unknown UDS/OBD2 services are refused client-side and again by the
/// host, because no safety-gate inputs travel over IPC. Only <c>SimulatedRawChannel</c> (in-process,
/// every response flagged simulated) has an explicit opt-in.
/// </summary>
public sealed class HostDiagnosticAdapter : IDiagnosticAdapter, IRawDiagnosticChannel, IDeviceWriteClient, IAsyncDisposable
{
    private readonly HostConnection _connection;
    private readonly DeviceInfo _device;
    private readonly ProtocolType? _requestedProtocol;
    private string? _activeStreamId;
    private bool _connected;
    private int _disposed;
    private int _disconnectedRaised;

    public HostDiagnosticAdapter(HostConnection connection, DeviceInfo device, ProtocolType? protocol = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _requestedProtocol = protocol ?? (device.Protocols.Count == 1 ? device.Protocols[0] : (ProtocolType?)null);
        _connection.LiveDataReceived += OnLiveData;
        _connection.Disconnected += OnDisconnected;
    }

    /// <inheritdoc />
    public string Name => _device.Name;

    /// <inheritdoc />
    public bool IsConnected => _connected;

    /// <inheritdoc />
    public bool IsSimulated => _device.IsSimulated;

    /// <inheritdoc />
    public IReadOnlyList<ProtocolType> SupportedProtocols => _device.Protocols;

    // ---- IRawDiagnosticChannel ----

    IReadOnlyList<ProtocolType> IRawDiagnosticChannel.SupportedProtocols => _device.Protocols;

    bool IRawDiagnosticChannel.IsSimulated => _device.IsSimulated;

    async Task<DiagnosticChannelHandle> IRawDiagnosticChannel.OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken)
    {
        EnsureConnected();

        var result = await _connection.SendTypedAsync<OpenChannelResult>(HostCommands.OpenChannel,
            new OpenChannelParams
            {
                DeviceId = addressing.DeviceId,
                Protocol = addressing.Protocol,
                RequestId = addressing.RequestId,
                ResponseId = addressing.ResponseId,
                IsExtended = addressing.IsExtended,
                TargetAddress = addressing.TargetAddress,
                SourceAddress = addressing.SourceAddress,
            }, cancellationToken).ConfigureAwait(false);

        var handle = new DiagnosticChannelHandle
        {
            ChannelId = result.ChannelId,
            DeviceId = _device.Id,
            Protocol = addressing.Protocol,
            IsSimulated = result.IsSimulated,
        };
        _rawChannels[handle.ChannelId] = handle;
        return handle;
    }

    async Task<RawDiagnosticResponse> IRawDiagnosticChannel.SendRequestAsync(DiagnosticChannelHandle channel, byte[] payload, int timeoutMs, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (!_rawChannels.ContainsKey(channel.ChannelId))
            throw new InvalidOperationException("Channel is not open on this adapter.");

        // Client-side defense-in-depth. The host also enforces this, but a caller casting the adapter
        // directly to IRawDiagnosticChannel must not be able to bypass the policy gate. No gate inputs
        // travel over IPC, so anything that is not a whitelisted read-only UDS/OBD2 service is refused
        // here, for simulated and real targets alike.
        var refusal = RawRequestGuard.TryRefuse(channel.Protocol, payload, channel.IsSimulated);
        if (refusal is not null)
            return refusal;

        var result = await _connection.SendTypedAsync<SendRequestResult>(HostCommands.SendRequest,
            new SendRequestParams
            {
                ChannelId = channel.ChannelId,
                PayloadBase64 = Convert.ToBase64String(payload),
                TimeoutMs = timeoutMs,
            }, cancellationToken).ConfigureAwait(false);

        if (result.IsPositive)
        {
            return new RawDiagnosticResponse
            {
                Data = Convert.FromBase64String(result.DataBase64 ?? ""),
                IsNegative = false,
                IsSimulated = result.IsSimulated,
            };
        }

        return new RawDiagnosticResponse
        {
            IsNegative = true,
            Negative = result.Negative,
            IsSimulated = result.IsSimulated,
        };
    }

    async Task IRawDiagnosticChannel.CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (!_rawChannels.Remove(channel.ChannelId))
            return;

        try
        {
            await _connection.SendTypedAsync<HostAck>(HostCommands.CloseChannel,
                new CloseChannelParams { ChannelId = channel.ChannelId }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort close; the channel will be cleaned up on the host when the connection drops.
        }
    }

    // ---- IDeviceWriteClient (ADR-017): the host makes every decision; this only carries the request. ----

    /// <summary>Covers the host's own limits (session, reset, wait for the ECU) with room to spare.</summary>
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);

    async Task<PrepareWriteResult> IDeviceWriteClient.PrepareWriteAsync(
        DiagnosticChannelHandle channel, OemRecordRef record, CancellationToken cancellationToken)
    {
        EnsureConnected();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WriteTimeout);
        return await _connection.SendTypedAsync<PrepareWriteResult>(HostCommands.PrepareWrite,
            new PrepareWriteParams { ChannelId = channel.ChannelId, Record = record }, limit.Token).ConfigureAwait(false);
    }

    async Task<SendWriteResult> IDeviceWriteClient.SendWriteAsync(
        DiagnosticChannelHandle channel, OemRecordRef record, byte[] payload, WriteApproval approval, CancellationToken cancellationToken)
    {
        EnsureConnected();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WriteTimeout);
        return await _connection.SendTypedAsync<SendWriteResult>(HostCommands.SendWrite,
            new SendWriteParams { ChannelId = channel.ChannelId, Record = record, PayloadBase64 = Convert.ToBase64String(payload), Approval = approval },
            limit.Token).ConfigureAwait(false);
    }

    Task<WriteRunStatus> IDeviceWriteClient.GetWriteStatusAsync(string runId, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return _connection.SendTypedAsync<WriteRunStatus>(HostCommands.WriteStatus, new WriteRunParams { RunId = runId }, cancellationToken);
    }

    Task<WriteRunStatus> IDeviceWriteClient.StopWriteAsync(string runId, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return _connection.SendTypedAsync<WriteRunStatus>(HostCommands.StopWrite, new WriteRunParams { RunId = runId }, cancellationToken);
    }

    private readonly Dictionary<string, DiagnosticChannelHandle> _rawChannels = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;

    /// <summary>
    /// Raised when the device host connection is lost mid-session (forwarded from <see cref="HostConnection"/>,
    /// and additionally when <see cref="PingAsync"/> fails). The app uses this to mark an in-flight
    /// recording "interrupted" and re-negotiate the session (ARCHITECTURE.md §1.1).
    /// </summary>
    public event EventHandler? Disconnected;

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_connected)
            return;

        await _connection.SendTypedAsync<ConnectResult>(HostCommands.Connect,
            new ConnectParams { DeviceId = _device.Id, Protocol = _requestedProtocol }, cancellationToken).ConfigureAwait(false);
        _connected = true;
        _activeStreamId = null;
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        if (_disposed == 1)
            return;

        if (_activeStreamId is not null)
        {
            try { await UnsubscribeLiveDataAsync(_activeStreamId).ConfigureAwait(false); }
            catch { }
            _activeStreamId = null;
        }

        if (_connected)
        {
            try { await _connection.SendTypedAsync<HostAck>(HostCommands.Disconnect, null).ConfigureAwait(false); }
            catch { }
            _connected = false;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadDTCsResult>(HostCommands.ReadDTCs, null, cancellationToken).ConfigureAwait(false);
        return result.Dtcs;
    }

    /// <inheritdoc />
    public async Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default)
    {
        // Checked here too so an unconfirmed clear never reaches the pipe; the host checks again.
        DtcClearGuard.RequireConfirmed(request);
        EnsureConnected();
        await _connection.SendTypedAsync<ClearDTCsResult>(HostCommands.ClearDTCs, request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadLiveDataResult>(HostCommands.ReadLiveData,
            new ReadLiveDataParams { PidNames = pidNames ?? Array.Empty<string>() }, cancellationToken).ConfigureAwait(false);
        return result.Pids;
    }

    /// <inheritdoc />
    public async Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadFreezeFrameResult>(HostCommands.ReadFreezeFrame, null, cancellationToken).ConfigureAwait(false);
        return result.FreezeFrame;
    }

    /// <inheritdoc />
    public async Task<ReadinessReport?> ReadReadinessAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadReadinessResult>(HostCommands.ReadReadiness, null, cancellationToken).ConfigureAwait(false);
        return result.Readiness;
    }

    /// <inheritdoc />
    public async Task<MonitorTestReport?> ReadMonitorTestsAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadMonitorTestsResult>(HostCommands.ReadMonitorTests, null, cancellationToken).ConfigureAwait(false);
        return result.Report;
    }

    /// <inheritdoc />
    public async Task<OnBoardTestSupportReport?> ReadOnBoardTestSupportAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<ReadOnBoardTestSupportResult>(HostCommands.ReadOnBoardTestSupport, null, cancellationToken).ConfigureAwait(false);
        return result.Support;
    }

    /// <inheritdoc />
    public async Task<OnBoardTestResult> RunOnBoardTestAsync(OnBoardTestParams request, CancellationToken cancellationToken = default)
    {
        // Checked here too so an unconfirmed test never reaches the pipe; the host checks again.
        OnBoardTestGuard.RequireConfirmed(request);
        EnsureConnected();
        var result = await _connection.SendTypedAsync<RunOnBoardTestResult>(HostCommands.RunOnBoardTest, request, cancellationToken).ConfigureAwait(false);
        return result.Result;
    }

    /// <inheritdoc />
    public async Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<GetVehicleInfoResult>(HostCommands.GetVehicleInfo, null, cancellationToken).ConfigureAwait(false);
        return result.VehicleInfo;
    }

    /// <summary>Starts live-data streaming; returns the subscription id to pass to <see cref="UnsubscribeLiveDataAsync"/>.</summary>
    public async Task<string> SubscribeLiveDataAsync(IReadOnlyList<string> pidNames, int intervalMs = 100, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var result = await _connection.SendTypedAsync<SubscribeLiveDataResult>(HostCommands.SubscribeLiveData,
            new SubscribeLiveDataParams { PidNames = pidNames ?? Array.Empty<string>(), IntervalMs = intervalMs }, cancellationToken).ConfigureAwait(false);
        _activeStreamId = result.StreamId;
        return result.StreamId;
    }

    /// <summary>Stops the live-data stream identified by <paramref name="streamId"/>.</summary>
    public async Task UnsubscribeLiveDataAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(streamId);
        await _connection.SendTypedAsync<HostAck>(HostCommands.UnsubscribeLiveData,
            new UnsubscribeLiveDataParams { StreamId = streamId }, cancellationToken).ConfigureAwait(false);
        if (_activeStreamId == streamId)
            _activeStreamId = null;
    }

    /// <summary>Heartbeat to the host (not part of <see cref="IDiagnosticAdapter"/>; used by the app's health watch).</summary>
    public async Task<PingResult> PingAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            return await _connection.SendTypedAsync<PingResult>(HostCommands.Ping, null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed heartbeat (host death or timeout) is treated as a disconnection for the UI.
            RaiseDisconnected();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.LiveDataReceived -= OnLiveData;
        _connection.Disconnected -= OnDisconnected;

        foreach (var handle in _rawChannels.Values.ToList())
        {
            try { await ((IRawDiagnosticChannel)this).CloseAsync(handle, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
        _rawChannels.Clear();

        try { await DisconnectAsync().ConfigureAwait(false); }
        catch { }
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    private void OnLiveData(object? sender, LiveDataUpdateEventArgs e) => LiveDataReceived?.Invoke(this, e);

    private void OnDisconnected(object? sender, EventArgs e) => RaiseDisconnected();

    private void RaiseDisconnected()
    {
        if (Interlocked.Exchange(ref _disconnectedRaised, 1) != 0)
            return;
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureConnected()
    {
        ThrowIfDisposed();
        if (!_connected)
            throw new InvalidOperationException("Not connected to a device.");
    }

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
}
