using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;
using GseTechPro.Devices.Discovery;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Protocols;
using GseTechPro.Devices.Protocols.IsoTp;
using GseTechPro.Devices.Protocols.J1939;
using GseTechPro.Devices.Protocols.Obd2;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.RawChannels;
using GseTechPro.Devices.Writes;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>
/// <see cref="IDiagnosticAdapter"/> backed by a vendor J2534 pass-thru DLL (loaded only in the x86
/// host). Raw frames returned by the driver are decoded by the pure <c>GseTechPro.Devices.Protocols</c>
/// decoders. The bus request/response byte flows follow the published standards (J1939-21/-73,
/// J1979/ISO 15031-5, ISO 15765-2, ISO 14229-1); the exact on-the-wire sequence against a specific
/// vehicle is verified on hardware (RLink X3), not asserted here.
/// </summary>
public sealed class J2534DiagnosticAdapter : IDiagnosticAdapter, IRawChannelSource, IVehicleWriteTransportSource
{
    /// <summary>J1939 source address used by the tool ("Off-Board Diagnostics #1", J1939-81).</summary>
    private const byte ToolSourceAddress = 0xF9;

    private readonly J2534PassThru _passThru;
    private readonly J2534DeviceDescriptor _descriptor;
    private readonly ProtocolType _protocol;
    private readonly J1939TransportProtocol _transport = new();

    private uint _deviceId;
    private uint _channelId;
    private bool _connected;
    private bool _released;

    /// <summary>The OBD-II physical layer the vehicle answered on (OBD2 mode only).</summary>
    private J2534ObdLink? _obdLink;

    /// <summary>One request on the bus at a time, so concurrent calls never steal each other's replies.</summary>
    private readonly SemaphoreSlim _bus = new(1, 1);

    private static readonly ProtocolType[] Supported = { ProtocolType.J1939, ProtocolType.J1708, ProtocolType.OBD2, ProtocolType.UDS };

    private static readonly Dictionary<ProtocolType, (uint RequestId, uint ResponseId, bool Extended)> DefaultCanIds = new()
    {
        [ProtocolType.UDS] = (0x7E0, 0x7E8, false),
        [ProtocolType.OBD2] = (0x7DF, 0x7E8, false),
    };

    internal J2534DiagnosticAdapter(J2534PassThru passThru, J2534DeviceDescriptor descriptor, ProtocolType protocol)
    {
        _passThru = passThru;
        _descriptor = descriptor;
        _protocol = protocol;
    }

    public string Name => _descriptor.Name;

    public bool IsConnected => _connected;

    public bool IsSimulated => false;

    public IReadOnlyList<ProtocolType> SupportedProtocols => Supported;

    // Streaming is not implemented for real J2534 hardware in this round; the event exists to satisfy
    // IDiagnosticAdapter and will be raised once a live-data push path is added.
#pragma warning disable CS0067
    public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_connected)
            return Task.CompletedTask;

        if (_protocol == ProtocolType.OBD2)
            return ConnectObd2Async(cancellationToken);
        if (_protocol == ProtocolType.J1939)
            return ConnectJ1939Async(cancellationToken);

        var (protocolId, flags, baudrate) = MapProtocol(_protocol);
        _deviceId = _passThru.OpenDevice();
        try
        {
            _channelId = _passThru.Connect(_deviceId, protocolId, flags, baudrate);
        }
        catch
        {
            _passThru.CloseDevice(_deviceId);
            throw;
        }

        try
        {
            // Without a filter a J2534 channel receives nothing at all, so this is not optional.
            _passThru.StartPassAllFilter(_channelId, protocolId, flags);
        }
        catch
        {
            try { _passThru.Disconnect(_channelId); } catch { }
            try { _passThru.CloseDevice(_deviceId); } catch { }
            throw;
        }

        _transport.Reset();
        _connected = true;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Listens (without transmitting) at each J1939 bit rate and keeps the first one with traffic, so a
    /// silent bus is reported instead of showing as connected.
    /// </summary>
    private async Task ConnectJ1939Async(CancellationToken cancellationToken)
    {
        _deviceId = _passThru.OpenDevice();
        try
        {
            var (protocolId, flags, _) = MapProtocol(ProtocolType.J1939);
            foreach (var bitrate in J1939Reads.Bitrates)
            {
                _channelId = _passThru.Connect(_deviceId, protocolId, flags, (uint)bitrate);
                var heard = false;
                try
                {
                    _passThru.StartPassAllFilter(_channelId, protocolId, flags);
                    heard = await J1939Reads.HearsTrafficAsync(ReadJ1939Batch, J1939Reads.Window, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (!heard)
                        try { _passThru.Disconnect(_channelId); } catch { }
                }

                if (!heard)
                    continue;
                _transport.Reset();
                _connected = true;
                Console.WriteLine($"[Host32] J2534 J1939: traffic heard at {bitrate} bit/s.");
                return;
            }

            throw new HostIpcException(HostErrorCodes.DeviceError,
                "No J1939 traffic at 250 or 500 kbit/s. Turn the key ON and check the cable.");
        }
        catch
        {
            try { _passThru.CloseDevice(_deviceId); } catch { }
            throw;
        }
    }

    private IReadOnlyList<J1939CanFrame> ReadJ1939Batch()
    {
        var frames = new List<J1939CanFrame>();
        foreach (var message in _passThru.ReadMessages(_channelId, 16, 50))
        {
            if (TryReadCanFrame(message, out var id, out var data))
                frames.Add(new J1939CanFrame(id, data.ToArray()));
        }
        return frames;
    }

    /// <summary>
    /// OBD-II protocol detection (SAE J1979 / ISO 15031-5): tries CAN, J1850 PWM, J1850 VPW, then the
    /// K-line (ISO 14230-4 fast init, then a 5-baud init whose key bytes say ISO 9141-2 or KWP2000),
    /// and keeps the first one on which the vehicle answers "mode $01 PID $00". Each attempt is
    /// read-only. The vehicle decides the protocol, so the technician never has to pick it.
    /// The K-line attempts come last because a 5-baud wake-up takes about 2–3 seconds.
    /// </summary>
    private async Task ConnectObd2Async(CancellationToken cancellationToken)
    {
        _deviceId = _passThru.OpenDevice();
        var attempts = new List<string>();
        var probe = Obd2Decoder.BuildRequest(Obd2Decoder.Mode01, 0x00);
        var openers = new (string Name, Func<J2534ObdLink> Open)[]
        {
            ("CAN (ISO 15765)", OpenCanLink),
            ("J1850 PWM", () => OpenJ1850Link(J1850Variant.Pwm)),
            ("J1850 VPW", () => OpenJ1850Link(J1850Variant.Vpw)),
            ("ISO 14230-4 fast init", OpenKwpFastInitLink),
            ("K-line 5-baud init", OpenFiveBaudLink),
        };

        foreach (var (name, open) in openers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            J2534ObdLink? link = null;
            try
            {
                link = open();
                var replies = await link.RequestAsync(probe, cancellationToken).ConfigureAwait(false);
                if (replies.Any(static r => r.Payload.Length >= 2 && r.Payload[0] == 0x41))
                {
                    _obdLink = link;
                    _channelId = link.ChannelId;
                    _connected = true;
                    Console.WriteLine($"[Host32] J2534 OBD-II: vehicle answered on {name}.");
                    return;
                }
                attempts.Add($"{name}: no reply");
            }
            catch (J2534Exception ex)
            {
                attempts.Add($"{name}: {ex.Message.TrimEnd('.')}");
            }

            if (link is not null)
                try { _passThru.Disconnect(link.ChannelId); } catch { }
        }

        var battery = _passThru.TryReadBatteryVolts(_deviceId);
        try { _passThru.CloseDevice(_deviceId); } catch { }

        var power = battery switch
        {
            null => "",
            < 8.0 => $" The interface sees only {battery:0.0} V on DLC pin 16: check the cable is seated.",
            _ => $" Battery at the DLC: {battery:0.0} V.",
        };
        throw new HostIpcException(HostErrorCodes.DeviceError,
            $"No OBD-II reply on CAN, J1850 PWM, J1850 VPW, ISO 14230 (KWP2000) or ISO 9141-2. Turn the ignition ON (engine off is fine) and check the cable.{power} Tried: {string.Join("; ", attempts)}.");
    }

    private J2534ObdLink OpenCanLink()
    {
        var channel = _passThru.Connect(_deviceId, J2534Protocol.Can, 0, 500_000);
        try
        {
            _passThru.StartPassAllFilter(channel, J2534Protocol.Can, 0);
        }
        catch
        {
            try { _passThru.Disconnect(channel); } catch { }
            throw;
        }
        return new J2534CanObdLink(_passThru, channel);
    }

    private J2534ObdLink OpenJ1850Link(J1850Variant variant)
    {
        var protocolId = variant == J1850Variant.Pwm ? J2534Protocol.J1850Pwm : J2534Protocol.J1850Vpw;
        uint channel;
        if (variant == J1850Variant.Pwm)
        {
            channel = _passThru.Connect(_deviceId, protocolId, 0, 41_600);
        }
        else
        {
            // J2534-1 names 10400 for VPW; fall back to the exact bit rate, 10416, for interfaces
            // that only accept that.
            try { channel = _passThru.Connect(_deviceId, protocolId, 0, 10_400); }
            catch (J2534Exception ex) when (ex.Status == J2534Status.ErrInvalidBaudrate)
            {
                channel = _passThru.Connect(_deviceId, protocolId, 0, 10_416);
            }
        }

        try
        {
            if (variant == J1850Variant.Pwm)
            {
                // PWM frames are acknowledged in-frame: the interface must know its own node address
                // and the functional address the ECUs answer to, or it never receives the replies.
                _passThru.SetConfig(channel, (J2534ConfigParam.NodeAddress, J1850Obd.ToolAddress));
                _passThru.AddToFunctionalLookupTable(channel, J1850Obd.ResponseTarget);
            }
            _passThru.StartPassAllFilter(channel, protocolId, 0, dataSize: J1850Obd.HeaderLength);
        }
        catch
        {
            try { _passThru.Disconnect(channel); } catch { }
            throw;
        }
        return new J2534HeaderObdLink(_passThru, channel, protocolId,
            variant == J1850Variant.Pwm ? ThreeByteHeaderCodec.J1850Pwm : ThreeByteHeaderCodec.J1850Vpw);
    }

    // ---- K-line (ISO 9141-2 / ISO 14230-4) ----

    /// <summary>K-line OBD initialisation address (ISO 9141-2 / ISO 14230-4).</summary>
    private const byte KLineObdAddress = 0x33;

    /// <summary>P3min: the tester waits this long after the wake-up before its first request.</summary>
    private static readonly TimeSpan KLineP3Min = TimeSpan.FromMilliseconds(60);

    /// <summary>Opens an ISO 9141 or ISO 14230 channel at 10.4 kbit/s with a pass-all filter.</summary>
    private uint OpenKLineChannel(uint protocolId)
    {
        var channel = _passThru.Connect(_deviceId, protocolId, 0, 10_400);
        try
        {
            _passThru.StartPassAllFilter(channel, protocolId, 0, dataSize: 1);
        }
        catch
        {
            try { _passThru.Disconnect(channel); } catch { }
            throw;
        }
        return channel;
    }

    /// <summary>ISO 14230-4 fast init: wake-up pattern plus StartCommunication (about 0.3 s).</summary>
    private J2534ObdLink OpenKwpFastInitLink()
    {
        var channel = OpenKLineChannel(J2534Protocol.Iso14230);
        void Init()
        {
            var request = PassThruMsg.Create();
            request.ProtocolID = J2534Protocol.Iso14230;
            var frame = Kwp2000Codec.BuildStartCommunication();
            frame.CopyTo(request.Data, 0);
            request.DataSize = (uint)frame.Length;
            var reply = _passThru.FastInit(channel, request);
            if (!Kwp2000Codec.IsStartCommunicationAccepted(J2534HeaderObdLink.FrameBytes(reply)))
                throw new J2534Exception(J2534Status.ErrFailed, "no positive StartCommunication reply to the fast init");
            Thread.Sleep(KLineP3Min);
        }

        try
        {
            Init();
        }
        catch
        {
            try { _passThru.Disconnect(channel); } catch { }
            throw;
        }
        return new J2534HeaderObdLink(_passThru, channel, J2534Protocol.Iso14230, Kwp2000Codec.Instance, Init);
    }

    /// <summary>
    /// 5-baud wake-up at 0x33. The key bytes tell which protocol answered: ISO 9141-2 stays on the
    /// ISO 9141 channel; KWP2000 (key byte 2 = 0x8F) is re-opened on an ISO 14230 channel, whose
    /// framing the interface then handles.
    /// </summary>
    private J2534ObdLink OpenFiveBaudLink()
    {
        var channel = OpenKLineChannel(J2534Protocol.Iso9141);
        KLineProtocol kind;
        try
        {
            var keyBytes = _passThru.FiveBaudInit(channel, KLineObdAddress);
            kind = KLineKeyBytes.Classify(keyBytes);
            if (kind == KLineProtocol.None)
                throw new J2534Exception(J2534Status.ErrFailed, $"unexpected key bytes {BitConverter.ToString(keyBytes)}");
        }
        catch
        {
            try { _passThru.Disconnect(channel); } catch { }
            throw;
        }

        if (kind == KLineProtocol.Iso9141)
        {
            Thread.Sleep(KLineP3Min);
            void Reinit()
            {
                _passThru.FiveBaudInit(channel, KLineObdAddress);
                Thread.Sleep(KLineP3Min);
            }
            return new J2534HeaderObdLink(_passThru, channel, J2534Protocol.Iso9141, ThreeByteHeaderCodec.Iso9141, Reinit);
        }

        // KWP2000 with a 5-baud wake-up: move to an ISO 14230 channel and wake the ECU there.
        try { _passThru.Disconnect(channel); } catch { }
        var kwpChannel = OpenKLineChannel(J2534Protocol.Iso14230);
        void KwpInit()
        {
            var keyBytes = _passThru.FiveBaudInit(kwpChannel, KLineObdAddress);
            if (KLineKeyBytes.Classify(keyBytes) != KLineProtocol.Kwp2000)
                throw new J2534Exception(J2534Status.ErrFailed, $"unexpected key bytes {BitConverter.ToString(keyBytes)} on ISO 14230");
            Thread.Sleep(KLineP3Min);
        }

        try
        {
            KwpInit();
        }
        catch
        {
            try { _passThru.Disconnect(kwpChannel); } catch { }
            throw;
        }
        return new J2534HeaderObdLink(_passThru, kwpChannel, J2534Protocol.Iso14230, Kwp2000Codec.Instance, KwpInit);
    }

    public async Task DisconnectAsync()
    {
        // Wait for any in-flight request (e.g. the host's live-data poll) so the vendor DLL is
        // never unloaded while another thread is still inside it.
        await _bus.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_connected)
                return;
            _connected = false;

            try { _passThru.Disconnect(_channelId); } catch { }
            try { _passThru.CloseDevice(_deviceId); } catch { }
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
        _passThru.Dispose(); // unloads the vendor DLL (adapter is single-use: connect → disconnect)
    }

    public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadDTCsCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DtcReadout>> ReadDTCsCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return _protocol switch
        {
            ProtocolType.J1939 => await ReadJ1939DTCsAsync(cancellationToken).ConfigureAwait(false),
            ProtocolType.OBD2 => await ReadObd2DTCsAsync(cancellationToken).ConfigureAwait(false),
            ProtocolType.UDS => await ReadUdsDTCsAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new HostIpcException(HostErrorCodes.Unsupported, $"DTC read is not implemented for '{_protocol}'."),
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
            case ProtocolType.J1939:
                await SendJ1939Async(J1939Pgn.Dm11, J1939Dm11.Encode(), cancellationToken).ConfigureAwait(false);
                break;
            case ProtocolType.OBD2:
            {
                // Functional request (CAN 0x7DF), as SAE J1979 has scan tools send $04: a 2009 Audi A4
                // ECM refused a physical clear to 0x7E0 with 7F 04 22 but cleared on 0x7DF.
                // Only a 44 reply means an ECU cleared. A refusal (e.g. 7F 04 22 with the engine
                // running) or silence must never be reported to the technician as "cleared".
                var link = ObdLink;
                var replies = await link.RequestFunctionalAsync(Obd2Decoder.BuildRequest(Obd2Decoder.Mode04), cancellationToken).ConfigureAwait(false);
                if (Obd2ClearResult.Evaluate(replies.Select(r => (EcuLabel(link, r), r.Payload)).ToList()) is { } problem)
                    throw new HostIpcException(HostErrorCodes.DeviceError, problem);
                break;
            }
            case ProtocolType.UDS:
                await SendAndDrainAsync(UdsDecoder.EncodeClearDiagnosticInformation(), cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new HostIpcException(HostErrorCodes.Unsupported, $"DTC clear is not implemented for '{_protocol}'.");
        }
    }

    public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadLiveDataCoreAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<PidValue>> ReadLiveDataCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return _protocol switch
        {
            ProtocolType.J1939 => await ReadJ1939LiveDataAsync(cancellationToken).ConfigureAwait(false),
            ProtocolType.OBD2 => await ReadObd2LiveDataAsync(cancellationToken).ConfigureAwait(false),
            _ => Array.Empty<PidValue>(),
        };
    }

    public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadFreezeFrameCoreAsync(cancellationToken), cancellationToken);

    private async Task<FreezeFrameData?> ReadFreezeFrameCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.OBD2)
            return null;

        // Mode $02 frame 0: same PID scaling as mode $01, but the request and reply carry the frame
        // number (SAE J1979 / ISO 15031-5 service $02).
        var values = new List<PidValue>();
        foreach (var pid in DefaultObd2Pids)
        {
            var replies = await ObdLink.RequestAsync(Obd2Decoder.BuildFreezeFrameRequest(pid), cancellationToken).ConfigureAwait(false);
            foreach (var reply in replies)
            {
                if (Obd2Decoder.DecodeFreezeFrameResponse(reply.Payload) is { Known: true } reading && reading.Pid == pid)
                {
                    values.Add(new PidValue { Name = reading.Name, Value = reading.Value, Unit = reading.Unit, Timestamp = Clock.UtcNow, IsSimulated = false });
                    break;
                }
            }
        }

        // No stored freeze frame (or no supported PID in it) is "not captured", not an empty snapshot.
        return values.Count == 0 ? null : new FreezeFrameData { CapturedAt = Clock.UtcNow, Pids = values };
    }

    public Task<ReadinessReport?> ReadReadinessAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadReadinessCoreAsync(cancellationToken), cancellationToken);

    private async Task<ReadinessReport?> ReadReadinessCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.OBD2)
            return null;

        // Service $01 PID $01 (SAE J1979): MIL, DTC count and which monitors are supported/complete.
        var link = ObdLink;
        var replies = await link.RequestAsync(Obd2Decoder.BuildRequest(Obd2Decoder.Mode01, Obd2Readiness.Pid), cancellationToken).ConfigureAwait(false);
        return Obd2Readiness.BuildReport(
            replies.Select(r => (EcuLabel(link, r), r.Payload)),
            isSimulated: false);
    }

    public Task<MonitorTestReport?> ReadMonitorTestsAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadMonitorTestsCoreAsync(cancellationToken), cancellationToken);

    private async Task<MonitorTestReport?> ReadMonitorTestsCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.OBD2)
            return null;

        // Service $06 (SAE J1979). Physical on CAN (ECM, 0x7E0): replies with several test records
        // are multi-frame, which the functional single-frame path cannot carry.
        var link = ObdLink;
        return await Obd2MonitorTests.ReadAsync(
            async (request, ct) => (await link.RequestAsync(request, ct).ConfigureAwait(false))
                .Select(r => (EcuLabel(link, r), r.Payload)).ToList(),
            link.IsCan,
            isSimulated: false,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<OnBoardTestSupportReport?> ReadOnBoardTestSupportAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => ReadOnBoardTestSupportCoreAsync(cancellationToken), cancellationToken);

    private async Task<OnBoardTestSupportReport?> ReadOnBoardTestSupportCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.OBD2)
            return null;

        // Service $08 TID $00 (SAE J1979), sent functionally like the clear so every OBD ECU answers.
        var link = ObdLink;
        var replies = await link.RequestFunctionalAsync(Obd2OnBoardTest.BuildRequest(ObdOnBoardTestIds.SupportedTests), cancellationToken).ConfigureAwait(false);
        return Obd2OnBoardTest.DecodeSupport(replies.Select(r => (EcuLabel(link, r), r.Payload)), isSimulated: false);
    }

    public async Task<OnBoardTestResult> RunOnBoardTestAsync(OnBoardTestParams request, CancellationToken cancellationToken = default)
    {
        OnBoardTestGuard.RequireConfirmed(request);
        return await OnBusAsync(() => RunOnBoardTestCoreAsync(request.TestId, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<OnBoardTestResult> RunOnBoardTestCoreAsync(byte testId, CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol != ProtocolType.OBD2)
            throw new HostIpcException(HostErrorCodes.Unsupported, "On-board tests (service $08) are OBD II only.");

        // Functional request (CAN 0x7DF), as SAE J1979 has scan tools send service $08. Only a 48 reply
        // means an ECU accepted; a refusal or silence is returned as such, never as "started".
        var link = ObdLink;
        var replies = await link.RequestFunctionalAsync(Obd2OnBoardTest.BuildRequest(testId), cancellationToken).ConfigureAwait(false);
        return Obd2OnBoardTest.Evaluate(testId, replies.Select(r => (EcuLabel(link, r), r.Payload)), isSimulated: false);
    }

    /// <summary>"ECU 7E8" on CAN (response id), "ECU $10" on header-framed links (source address).</summary>
    private static string EcuLabel(J2534ObdLink link, Obd2Response reply) =>
        link.IsCan ? $"ECU 7{reply.EcuAddress:X2}" : $"ECU ${reply.EcuAddress:X2}";

    public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(() => GetVehicleInfoCoreAsync(cancellationToken), cancellationToken);

    private async Task<VehicleInfo> GetVehicleInfoCoreAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        if (_protocol == ProtocolType.OBD2)
        {
            // Mode $09 PID $02. Vehicles before about MY2005 may not support it; then the VIN stays
            // unknown and the technician selects the vehicle manually. Never guess a VIN.
            var replies = await ObdLink.RequestAsync(Obd2Decoder.BuildRequest(Obd2Decoder.Mode09, 0x02), cancellationToken).ConfigureAwait(false);
            return new VehicleInfo { Vin = J1850Obd.DecodeVin(replies), Protocol = _protocol, Ecus = Array.Empty<EcuInfo>() };
        }

        if (_protocol == ProtocolType.J1939)
            return new VehicleInfo { Vin = await ReadJ1939VinAsync(cancellationToken).ConfigureAwait(false), Protocol = _protocol, Ecus = Array.Empty<EcuInfo>() };

        // No VIN request is defined here for the other protocols; never fabricate one.
        return new VehicleInfo { Vin = null, Protocol = _protocol, Ecus = Array.Empty<EcuInfo>() };
    }

    // ---- J1939 ----

    /// <summary>
    /// Requests Vehicle Identification (PGN 65260) from all ECUs and returns the first VIN reported.
    /// The reply is normally a BAM multi-packet message; a short one may arrive as a single frame.
    /// </summary>
    private async Task<string?> ReadJ1939VinAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2 && !cancellationToken.IsCancellationRequested; attempt++)
        {
            _transport.Reset();
            await SendPgnRequestAsync(J1939Pgn.VehicleIdentification, cancellationToken).ConfigureAwait(false);

            var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(1500);
            while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
            {
                foreach (var message in _passThru.ReadMessages(_channelId, 16, 50))
                {
                    if (!TryReadCanFrame(message, out var id, out var data))
                        continue;

                    if (J1939Identifier.Parse(id).Pgn == J1939Pgn.VehicleIdentification
                        && J1939Vin.Decode(data) is { } single)
                        return single;

                    if (_transport.Feed(id, data) is { } complete
                        && complete.Pgn == J1939Pgn.VehicleIdentification
                        && J1939Vin.Decode(complete.Data) is { } vin)
                        return vin;
                }
            }
        }
        return null;
    }

    private Task<IReadOnlyList<DtcReadout>> ReadJ1939DTCsAsync(CancellationToken cancellationToken) =>
        J1939Reads.ReadDtcsAsync(_transport, RequestPgn, ReadJ1939Batch, J1939Reads.Window, cancellationToken);

    private async Task<IReadOnlyList<PidValue>> ReadJ1939LiveDataAsync(CancellationToken cancellationToken)
    {
        var readings = await J1939Reads.ReadLiveDataAsync(RequestPgn, ReadJ1939Batch, J1939Reads.Window, cancellationToken).ConfigureAwait(false);
        return readings.Select(r => new PidValue { Name = r.Name, Value = r.Value, Unit = r.Unit, Timestamp = Clock.UtcNow, IsSimulated = false }).ToArray();
    }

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
        // DM11 (and DM3) are PDU2 messages; the destination is broadcast (0xFF).
        var id = J1939Identifier.Build(priority: 6, edp: 0, dp: 0, pf: (pgn >> 8) & 0xFF, ps: 0xFF, sa: ToolSourceAddress);
        WriteCanFrame(id, payload);
        return Task.CompletedTask;
    }

    private void WriteCanFrame(uint id, ReadOnlySpan<byte> data)
    {
        var message = PassThruMsg.Create();
        message.ProtocolID = J2534Protocol.Can;
        message.TxFlags = J2534TxFlags.Can29BitId;
        // SAE J2534-1 §6.4.2/§7.2.3.1: the 29-bit CAN id is big-endian in Data[0..3], payload in
        // Data[4..], DataSize = 4 + payloadLength.
        message.DataSize = (uint)(CanFraming.IdByteCount + data.Length);
        CanFraming.WriteId(id, message.Data.AsSpan(0, CanFraming.IdByteCount));
        data.CopyTo(message.Data.AsSpan(CanFraming.IdByteCount));
        _passThru.WriteMessages(_channelId, new[] { message }, 1000);
    }

    /// <summary>Extracts the big-endian CAN id and payload from a received <see cref="PassThruMsg"/>.</summary>
    private static bool TryReadCanFrame(PassThruMsg message, out uint id, out ReadOnlySpan<byte> data)
    {
        id = 0;
        data = default;
        if (!J2534IsoTpTransceiver.IsBusData(message) || message.DataSize < CanFraming.IdByteCount)
            return false;
        id = CanFraming.ReadId(message.Data.AsSpan(0, CanFraming.IdByteCount));
        data = message.Data.AsSpan(CanFraming.IdByteCount, (int)message.DataSize - CanFraming.IdByteCount);
        return true;
    }

    // ---- OBD-II ----

    /// <summary>
    /// Reads stored (mode $03) then pending (mode $07) DTCs. A code can appear in both lists; it is then
    /// reported once per status, as scan tools show it.
    /// </summary>
    private async Task<IReadOnlyList<DtcReadout>> ReadObd2DTCsAsync(CancellationToken cancellationToken)
    {
        var stored = await ReadObd2DtcModeAsync(Obd2Decoder.Mode03, cancellationToken).ConfigureAwait(false);
        var pending = await ReadObd2DtcModeAsync(Obd2Decoder.Mode07, cancellationToken).ConfigureAwait(false);
        return stored.Concat(pending)
            .DistinctBy(static d => (d.Code, d.Status))
            .ToArray();
    }

    private async Task<IReadOnlyList<DtcReadout>> ReadObd2DtcModeAsync(byte mode, CancellationToken cancellationToken)
    {
        var replies = await ObdLink.RequestAsync(Obd2Decoder.BuildRequest(mode), cancellationToken).ConfigureAwait(false);
        if (!ObdLink.IsCan)
            return J1850Obd.DecodeDtcs(replies, mode);
        return replies.SelectMany(r => Obd2Decoder.DecodeDtcResponse(r.Payload, mode)).ToArray();
    }

    private async Task<IReadOnlyList<PidValue>> ReadObd2LiveDataAsync(CancellationToken cancellationToken)
    {
        var values = await ReadObd2PidsAsync(Obd2Decoder.Mode01, DefaultObd2Pids, cancellationToken).ConfigureAwait(false);
        return values;
    }

    private static readonly byte[] DefaultObd2Pids = { 0x0C, 0x05, 0x0D, 0x0B, 0x11, 0x42 };

    private async Task<IReadOnlyList<PidValue>> ReadObd2PidsAsync(byte mode, byte[] pids, CancellationToken cancellationToken)
    {
        var values = new List<PidValue>();
        foreach (var pid in pids)
        {
            var replies = await ObdLink.RequestAsync(Obd2Decoder.BuildRequest(mode, pid), cancellationToken).ConfigureAwait(false);
            if (replies.Count == 0)
                continue;
            var reading = Obd2Decoder.DecodePidResponse(replies[0].Payload);
            if (reading.Known)
                values.Add(new PidValue { Name = reading.Name, Value = reading.Value, Unit = reading.Unit, Timestamp = Clock.UtcNow, IsSimulated = false });
        }
        return values;
    }

    // ---- UDS ----

    private async Task<IReadOnlyList<DtcReadout>> ReadUdsDTCsAsync(CancellationToken cancellationToken)
    {
        var response = await SendAndReceiveAsync(UdsDecoder.EncodeReadDtcInformation(), cancellationToken).ConfigureAwait(false);
        return UdsDecoder.DecodeReadDtcInformation(response);
    }

    // ---- ISO 15765 (software) over raw CAN ----

    private const uint RequestCanId = 0x7E0;  // OBD-II engine ECU physical request id (11-bit, ISO 15765-4)
    private const uint ResponseCanId = 0x7E8; // OBD-II engine ECU response id (11-bit, ISO 15765-4)

    /// <summary>ISO 14229 / J1979 negative response code "response pending": keep waiting.</summary>
    private const byte ResponsePending = 0x78;

    /// <summary>
    /// Sends one OBD-II/UDS request to the engine ECU and returns its response, or an empty array on
    /// timeout. Flow control for multi-frame replies (the VIN) is handled by the transceiver.
    /// </summary>
    private async Task<byte[]> SendAndReceiveAsync(byte[] request, CancellationToken cancellationToken)
    {
        var transceiver = new J2534IsoTpTransceiver(_passThru, _channelId, RequestCanId, ResponseCanId, isExtended: false);
        try
        {
            var response = await transceiver.SendAndReceiveAsync(request, 1500, cancellationToken).ConfigureAwait(false);

            // 7F <service> 78: the ECU is busy and will answer later (bounded retries).
            for (var i = 0; i < 10 && IsResponsePending(response, request[0]); i++)
                response = await transceiver.ReceiveAsync(5000, cancellationToken).ConfigureAwait(false);

            return response;
        }
        catch (TimeoutException)
        {
            return Array.Empty<byte>();
        }
    }

    private static bool IsResponsePending(byte[] response, byte service) =>
        response.Length >= 3 && response[0] == 0x7F && response[1] == service && response[2] == ResponsePending;

    private async Task SendAndDrainAsync(byte[] request, CancellationToken cancellationToken)
    {
        _ = await SendAndReceiveAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static (uint ProtocolId, uint Flags, uint Baudrate) MapProtocol(ProtocolType protocol) => protocol switch
    {
        // PassThruConnect's Flags parameter (Table 9) carries CAN_29BIT_ID for a 29-bit J1939 channel;
        // the per-message TxFlags/RxStatus also carry CAN_29BIT_ID (bit #8) on each message.
        ProtocolType.J1939 => (J2534Protocol.Can, J2534TxFlags.Can29BitId, 250_000),
        ProtocolType.OBD2 => (J2534Protocol.Can, 0, 500_000),
        ProtocolType.UDS => (J2534Protocol.Can, 0, 500_000),
        ProtocolType.J1708 => (J2534Protocol.SciAEngine, 0, 9_600),
        _ => throw new HostIpcException(HostErrorCodes.Unsupported, $"No J2534 protocol mapping for '{protocol}'."),
    };

    /// <summary>Opens a raw channel on this J2534 adapter using software ISO-TP over raw CAN.</summary>
    public Task<IRawDiagnosticChannel> OpenRawChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureConnected();

        if (addressing.Protocol is not (ProtocolType.UDS or ProtocolType.OBD2))
            throw new HostIpcException(HostErrorCodes.Unsupported, $"Raw channels are not implemented for '{addressing.Protocol}' over J2534 in this round.");

        if (_obdLink is { IsCan: false })
            throw new HostIpcException(HostErrorCodes.Unsupported, $"Raw channels need CAN; this vehicle uses {_obdLink.Name}.");

        var defaults = DefaultCanIds[addressing.Protocol];
        var requestId = addressing.RequestId ?? defaults.RequestId;
        var responseId = addressing.ResponseId ?? defaults.ResponseId;
        var isExtended = addressing.IsExtended || defaults.Extended;

        // Read-only on real hardware: no enable knob exists, and the channel refuses non-read-only
        // services itself as well (two independent layers).
        return Task.FromResult<IRawDiagnosticChannel>(
            new ReadOnlyRawChannel(new J2534RawChannel(_passThru, _channelId, requestId, responseId, isExtended)));
    }

    /// <summary>
    /// Write transport for the host's <see cref="WriteSession"/> (ADR-017). Unlike the raw channel it takes no default
    /// CAN ids: the module must be addressed explicitly.
    /// </summary>
    public IVehicleWriteTransport OpenWriteTransport(DiagnosticChannelAddressing addressing)
    {
        EnsureConnected();
        if (addressing.Protocol != ProtocolType.UDS || addressing.RequestId is not { } requestId || addressing.ResponseId is not { } responseId)
            throw new HostIpcException(HostErrorCodes.Unsupported, "Resets need a UDS module with known CAN ids.");
        if (_protocol == ProtocolType.J1708 || _obdLink is { IsCan: false })
            throw new HostIpcException(HostErrorCodes.Unsupported, "Resets need a CAN connection.");
        return new J2534WriteTransport(_passThru, _channelId, requestId, responseId, addressing.IsExtended, _bus, () => _connected);
    }

    private void EnsureConnected()
    {
        if (!_connected)
            throw new InvalidOperationException("Not connected to a J2534 device.");
    }

    private J2534ObdLink ObdLink =>
        _obdLink ?? throw new InvalidOperationException("No OBD-II link: connect in OBD-II mode first.");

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
