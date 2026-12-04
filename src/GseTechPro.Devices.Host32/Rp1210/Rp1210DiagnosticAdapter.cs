using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;
using GseTechPro.Devices.Discovery;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.J1708;
using GseTechPro.Devices.Protocols.J1939;

namespace GseTechPro.Devices.Host32.Rp1210;

/// <summary>
/// <see cref="IDiagnosticAdapter"/> backed by a vendor RP1210 API DLL (loaded only in the x86 host).
/// Raw messages returned by the driver are decoded by the pure <c>GseTechPro.Devices.Protocols</c>
/// decoders. The exact message byte framing and connect-status bitfield are vendor-specific and
/// confirmed on hardware (Nexiq USB-Link / Noregon DLA+), not asserted here.
/// </summary>
public sealed class Rp1210DiagnosticAdapter : IDiagnosticAdapter, IRawChannelSource
{
    /// <summary>J1939 source address used by the tool.</summary>
    private const byte ToolSourceAddress = 0xF9;

    /// <summary>J1708 message priority prefix for the tool's requests ("all other messages", SAE J1708 Table 1).</summary>
    private const byte J1708RequestPriority = 7;

    /// <summary>J1708/J1587 engine #1 MID (the target of diagnostic-data requests).</summary>
    private const byte J1708EngineMid = 0x80;

    private readonly Rp1210Api _api;
    private readonly Rp1210VendorDescriptor _descriptor;
    private readonly ProtocolType _protocol;
    private readonly J1939TransportProtocol _transport = new();

    private short _clientId;
    private bool _connected;
    private bool _released;

    /// <summary>
    /// One request on the bus at a time. The host polls live data in the background, so without this
    /// a poll and a DTC read would interleave their RP1210_ReadMessage calls and steal each other's
    /// replies; disconnect also waits so the vendor DLL is never unloaded mid-call.
    /// </summary>
    private readonly SemaphoreSlim _bus = new(1, 1);

    private static readonly ProtocolType[] Supported = { ProtocolType.J1939, ProtocolType.J1708, ProtocolType.OBD2 };

    internal Rp1210DiagnosticAdapter(Rp1210Api api, Rp1210VendorDescriptor descriptor, ProtocolType protocol)
    {
        _api = api;
        _descriptor = descriptor;
        _protocol = protocol;
    }

    public string Name => _descriptor.DeviceName;

    public bool IsConnected => _connected;

    public bool IsSimulated => false;

    public IReadOnlyList<ProtocolType> SupportedProtocols => Supported;

    // Streaming is not implemented for real RP1210 hardware in this round; the event exists to satisfy
    // IDiagnosticAdapter and will be raised once a live-data push path is added.
#pragma warning disable CS0067
    public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_connected)
            return;

        if (_protocol == ProtocolType.J1939)
        {
            await ConnectJ1939Async(cancellationToken).ConfigureAwait(false);
            return;
        }

        // The numeric device id comes from the implementation's own INI ([DeviceInformationN] DeviceID).
        _clientId = _api.ClientConnect(deviceId: _descriptor.DeviceId, protocol: Rp1210ProtocolString(_protocol), connectStatus: 0, bufferSize: 4096);
        _transport.Reset();
        _api.PassAllMessages(_clientId);
        _connected = true;
    }

    /// <summary>
    /// Listens (without transmitting) at each J1939 bit rate and keeps the first one with traffic, so a
    /// silent bus is reported instead of showing as connected.
    /// </summary>
    private async Task ConnectJ1939Async(CancellationToken cancellationToken)
    {
        foreach (var bitrate in J1939Reads.Bitrates)
        {
            _clientId = _api.ClientConnect(_descriptor.DeviceId, $"{Rp1210ProtocolString(_protocol)}:Baud={bitrate / 1000}", connectStatus: 0, bufferSize: 4096);
            var heard = false;
            try
            {
                _api.PassAllMessages(_clientId);
                heard = await J1939Reads.HearsTrafficAsync(ReadJ1939Batch, J1939Reads.Window, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!heard)
                    try { _api.ClientDisconnect(_clientId); } catch { }
            }

            if (!heard)
                continue;
            _transport.Reset();
            _connected = true;
            Console.WriteLine($"[Host32] RP1210 J1939: traffic heard at {bitrate} bit/s.");
            return;
        }

        throw new HostIpcException(HostErrorCodes.DeviceError,
            "No J1939 traffic at 250 or 500 kbit/s. Turn the key ON and check the cable.");
    }

    private IReadOnlyList<J1939CanFrame> ReadJ1939Batch()
    {
        var message = _api.ReadMessage(_clientId, 1024, blockOnRead: false);
        return Rp1210Framing.TryParseCan(Rp1210Framing.StripTimestamp(message), out var id, out var data)
            ? new[] { new J1939CanFrame(id, data.ToArray()) }
            : Array.Empty<J1939CanFrame>();
    }

    public async Task DisconnectAsync()
    {
        await _bus.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_connected)
                return;
            _connected = false;
            try { _api.ClientDisconnect(_clientId); } catch { }
            _transport.Reset();
            Release();
        }
        finally
        {
            _bus.Release();
        }
    }

    private void Release()
    {
        if (_released)
            return;
        _released = true;
        _api.Dispose(); // unloads the vendor DLL (adapter is single-use: connect → disconnect)
    }

    public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadDTCsCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DtcReadout>> ReadDTCsCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return _protocol switch
        {
            ProtocolType.J1708 => await ReadJ1708DTCsAsync(cancellationToken).ConfigureAwait(false),
            ProtocolType.J1939 => await ReadJ1939DTCsAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new HostIpcException(HostErrorCodes.Unsupported, $"DTC read is not implemented for '{_protocol}' over RP1210."),
        };
    }

    public async Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default)
    {
        DtcClearGuard.RequireConfirmed(request);
        await OnBusAsync(async () => { await ClearDTCsCoreAsync(cancellationToken).ConfigureAwait(false); return true; }, cancellationToken).ConfigureAwait(false);
    }

    private async Task ClearDTCsCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        switch (_protocol)
        {
            case ProtocolType.J1708:
                // J1587 clear: request PID 194 (0xC2) with the clear command (0x01) to MID 128 (engine #1).
                _api.SendMessage(_clientId, J1708Request(0x01));
                break;
            case ProtocolType.J1939:
                await SendJ1939Async(J1939Pgn.Dm11, J1939Dm11.Encode(), cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new HostIpcException(HostErrorCodes.Unsupported, $"DTC clear is not implemented for '{_protocol}' over RP1210.");
        }
    }

    public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadLiveDataCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<PidValue>> ReadLiveDataCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.J1939)
            return Array.Empty<PidValue>();

        var readings = await J1939Reads.ReadLiveDataAsync(RequestPgn, ReadJ1939Batch, J1939Reads.Window, cancellationToken).ConfigureAwait(false);
        return readings.Select(r => new PidValue { Name = r.Name, Value = r.Value, Unit = r.Unit, Timestamp = Clock.UtcNow, IsSimulated = false }).ToArray();
    }

    public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        return Task.FromResult<FreezeFrameData?>(null); // RP1210 freeze-frame capture is not in this round
    }

    public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        return Task.FromResult(new VehicleInfo { Vin = null, Protocol = _protocol, Ecus = Array.Empty<EcuInfo>() });
    }

    private async Task<IReadOnlyList<DtcReadout>> ReadJ1708DTCsAsync(CancellationToken cancellationToken)
    {
        // J1587 §3.8.3: request diagnostic data from MID 128 (engine #1) via PID 194 (0xC2), command 0x00 = all.
        _api.SendMessage(_clientId, J1708Request(0x00));

        var results = new List<DtcReadout>();
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(1000);
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            var message = _api.ReadMessage(_clientId, 1024, blockOnRead: false);
            // RP1210_ReadMessage prepends a 4-byte timestamp: [ts(4)][MID][PID][data].
            var body = Rp1210Framing.StripTimestamp(message);
            if (body.Length < 3)
                continue;
            results.AddRange(J1587Decoder.DecodeDtcReport(body[0], body[1], body[2..]));
        }
        return results;
    }

    /// <summary>Builds a J1708 request message with the 1-byte priority prefix RP1210 requires.</summary>
    private static byte[] J1708Request(byte command) =>
        new byte[] { J1708RequestPriority, J1708EngineMid, J1587Decoder.PidDiagnosticData, command };

    private Task<IReadOnlyList<DtcReadout>> ReadJ1939DTCsAsync(CancellationToken cancellationToken) =>
        J1939Reads.ReadDtcsAsync(_transport, RequestPgn, ReadJ1939Batch, J1939Reads.Window, cancellationToken);

    private void RequestPgn(uint pgn) => _ = SendPgnRequestAsync(pgn, CancellationToken.None);

    private Task SendPgnRequestAsync(uint pgn, CancellationToken cancellationToken)
    {
        var id = J1939PgnRequest.BuildId(destinationAddress: 0xFF, sourceAddress: ToolSourceAddress);
        var data = J1939PgnRequest.Encode(pgn);
        WriteCanFrame(id, data);
        return Task.CompletedTask;
    }

    private Task SendJ1939Async(uint pgn, byte[] payload, CancellationToken cancellationToken)
    {
        var id = J1939Identifier.Build(priority: 6, edp: 0, dp: 0, pf: (pgn >> 8) & 0xFF, ps: 0xFF, sa: ToolSourceAddress);
        WriteCanFrame(id, payload);
        return Task.CompletedTask;
    }

    private void WriteCanFrame(uint id, ReadOnlySpan<byte> data)
    {
        // RP1210 CAN framing (TMC RP1210C §10.3): [frame-type = 29-bit][id BE(4)][data].
        _api.SendMessage(_clientId, Rp1210Framing.BuildCan(id, data));
    }

    private static string Rp1210ProtocolString(ProtocolType protocol) => protocol switch
    {
        // Prefer the "CAN" framing (TMC RP1210C §10.3) so the raw 29-bit CAN id feeds J1939TransportProtocol
        // for BAM/TP reassembly, rather than the "J1939" [PGN][How][SA][DA] framing.
        ProtocolType.J1939 => "CAN",
        ProtocolType.J1708 => "J1708",
        ProtocolType.OBD2 => "ISO15765",
        _ => throw new HostIpcException(HostErrorCodes.Unsupported, $"No RP1210 protocol string for '{protocol}'."),
    };

    /// <summary>
    /// Raw channels over RP1210 are not implemented in this round; the simulator path exercises
    /// J1939/UDS raw requests. Real RP1210 raw support is future hardware-verified work.
    /// </summary>
    public Task<IRawDiagnosticChannel> OpenRawChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new HostIpcException(HostErrorCodes.Unsupported, "Raw diagnostic channels are not implemented for RP1210 in this round.");
    }

    private void EnsureConnected()
    {
        if (!_connected)
            throw new InvalidOperationException("Not connected to an RP1210 device.");
    }

    private async Task<T> OnBusAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        await _bus.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _bus.Release();
        }
    }

    private readonly record struct RawFrame(uint Id, byte[] Data);
}
