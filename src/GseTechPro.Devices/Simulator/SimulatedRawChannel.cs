using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.IsoTp;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;

namespace GseTechPro.Devices.Simulator;

/// <summary>
/// In-process raw diagnostic channel for the simulator. Opens a channel to the simulated Allison
/// transmission ECU and routes UDS requests over an in-memory ISO-TP bus or J1939 requests directly.
/// All responses are flagged <see cref="RawDiagnosticResponse.IsSimulated"/>.
///
/// This is the only raw channel with an explicit enable knob for state-changing requests
/// (<see cref="SetAllowStateChanging"/>, off by default, per channel handle). It is an extra
/// simulator-only safety layered under <see cref="PolicyGatedRawChannel"/>: the four-gate policy
/// decision is made by the decorator, and the simulator additionally needs the knob before it will
/// forward a non-read-only service to the fixture ECU. Real-device channels (J2534, host IPC) have no
/// such knob and refuse those services unconditionally.
/// </summary>
public sealed class SimulatedRawChannel : IRawDiagnosticChannel
{
    private static readonly ProtocolType[] Supported = { ProtocolType.UDS, ProtocolType.J1939 };

    private readonly AllisonSimEcu _ecu;
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.Ordinal);

    public SimulatedRawChannel(AllisonSimEcu? ecu = null)
    {
        _ecu = ecu ?? new AllisonSimEcu();
    }

    public IReadOnlyList<ProtocolType> SupportedProtocols => Supported;

    public bool IsSimulated => true;

    public Task<DiagnosticChannelHandle> OpenChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Supported.Contains(addressing.Protocol))
            throw new NotSupportedException($"Protocol '{addressing.Protocol}' is not supported by the simulator raw channel.");

        var channelId = Guid.NewGuid().ToString("N");
        var handle = new DiagnosticChannelHandle
        {
            ChannelId = channelId,
            DeviceId = SimulatorDeviceProvider.SimulatorDeviceId,
            Protocol = addressing.Protocol,
            IsSimulated = true,
        };
        _channels[channelId] = new ChannelState(addressing);
        return Task.FromResult(handle);
    }

    public async Task<RawDiagnosticResponse> SendRequestAsync(
        DiagnosticChannelHandle channel,
        byte[] payload,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_channels.TryGetValue(channel.ChannelId, out var state))
            throw new InvalidOperationException("Channel is not open.");

        return state.Addressing.Protocol switch
        {
            ProtocolType.UDS => await SendUdsAsync(state, payload, timeoutMs, cancellationToken).ConfigureAwait(false),
            ProtocolType.J1939 => SendJ1939(state, payload),
            _ => throw new NotSupportedException(),
        };
    }

    public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _channels.Remove(channel.ChannelId);
        return Task.CompletedTask;
    }

    private async Task<RawDiagnosticResponse> SendUdsAsync(
        ChannelState state,
        byte[] payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        // The simulator ECU is not a real bus, but UDS/OBD2 state-changing and unknown services are
        // still refused unless the caller explicitly opted in with SetAllowStateChanging.
        // J1939 state-changing requests (DM3/DM11) use the same knob.
        if (!state.AllowStateChanging)
        {
            var refusal = RawRequestGuard.TryRefuse(state.Addressing.Protocol, payload, isSimulated: true);
            if (refusal is not null)
                return refusal;
        }

        var bus = new SimulatedIsoTpBus();
        var tool = bus.CreateToolTransceiver();

        // Run the ECU side on a short-lived background task.
        var ecuTask = Task.Run(async () =>
        {
            var ecuTransceiver = bus.CreateEcuTransceiver();
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var request = await ecuTransceiver.ReceiveAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
                    var response = _ecu.HandleUdsRequest(request);
                    await ecuTransceiver.SendAsync(response, timeoutMs, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // ECU side exits when the tool side is done.
            }
            catch (OperationCanceledException)
            {
                // Expected on cancellation.
            }
        }, cancellationToken);

        try
        {
            var client = new UdsRawClient(tool, isSimulated: true);
            return await client.RequestAsync(payload, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Give the ECU side a moment to finish sending any pending frame, then stop the loop.
            try { await ecuTask.WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false); }
            catch { /* best-effort cleanup */ }
        }
    }

    private RawDiagnosticResponse SendJ1939(ChannelState state, byte[] payload)
    {
        // J1939 DM3/DM11 are state-changing clears. The simulator refuses them unless the caller
        // has explicitly enabled state-changing requests on this channel.
        var response = _ecu.HandleJ1939Request(payload, state.AllowStateChanging);
        if (response is null)
        {
            return new RawDiagnosticResponse
            {
                IsNegative = true,
                Negative = new DiagnosticNegativeResponse
                {
                    ServiceId = payload.Length > 0 ? payload[0] : (byte)0,
                    Nrc = UdsNrc.RequestOutOfRange,
                    Name = UdsNrc.GetName(UdsNrc.RequestOutOfRange)!,
                    IsSimulated = true,
                },
                IsSimulated = true,
            };
        }

        return new RawDiagnosticResponse
        {
            Data = response,
            IsNegative = false,
            IsSimulated = true,
        };
    }

    /// <summary>
    /// Enables or disables state-changing requests on a simulator channel. When disabled (the default),
    /// UDS/OBD2 state-changing services (0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27, …) and unknown services
    /// are refused, and J1939 DM3/DM11 are refused. When enabled, those requests are forwarded to the
    /// simulated ECU (responses stay flagged simulated). This is a simulator-only knob: it does not
    /// replace the four-gate check in <see cref="PolicyGatedRawChannel"/>, and no equivalent exists
    /// for real hardware.
    /// </summary>
    public void SetAllowStateChanging(DiagnosticChannelHandle handle, bool allow)
    {
        if (_channels.TryGetValue(handle.ChannelId, out var state))
            state.AllowStateChanging = allow;
    }

    private sealed class ChannelState
    {
        public ChannelState(DiagnosticChannelAddressing addressing) => Addressing = addressing;

        public DiagnosticChannelAddressing Addressing { get; }
        public bool AllowStateChanging { get; set; }
    }
}
