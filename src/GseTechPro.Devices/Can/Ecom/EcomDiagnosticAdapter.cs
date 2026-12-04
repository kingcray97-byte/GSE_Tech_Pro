using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;
using GseTechPro.Devices.Protocols.J1939;

namespace GseTechPro.Devices.Can.Ecom;

/// <summary>
/// J1939 diagnostics through an ECOM CAN-to-USB adapter, in the 64-bit app (the vendor ships
/// <c>ecommlib64.dll</c>). Connect first listens at each J1939 bit rate in listen-only mode, so a wrong bit
/// rate never puts error frames on the bus, and only then reopens at the rate it heard to send requests.
/// <para>
/// Reads active and previously active codes (DM1/DM2), live data and the VIN. Clearing codes is refused:
/// the DM11 clear has not been checked against J1939-73 or a real ECU yet.
/// </para>
/// <para><b>Not verified on hardware.</b></para>
/// </summary>
public sealed class EcomDiagnosticAdapter : IDiagnosticAdapter
{
    /// <summary>J1939 source address used by the tool ("Off-Board Diagnostics #1", J1939-81).</summary>
    private const byte ToolSourceAddress = 0xF9;

    private readonly IEcomCanPort _port;
    private readonly ProtocolType _protocol;
    private readonly J1939TransportProtocol _transport = new();
    private readonly TimeSpan _window;
    private readonly SemaphoreSlim _bus = new(1, 1);
    private bool _connected;

    public EcomDiagnosticAdapter(uint serialNumber, ProtocolType protocol)
        : this(new EcomCanPort(serialNumber), protocol, J1939Reads.Window,
               serialNumber == 0 ? "ECOM CAN adapter" : $"ECOM S/N {serialNumber}")
    {
    }

    /// <summary>Test seam: a fake port and a short listening window.</summary>
    public EcomDiagnosticAdapter(IEcomCanPort port, ProtocolType protocol, TimeSpan window, string name = "ECOM CAN adapter")
    {
        _port = port;
        _protocol = protocol;
        _window = window;
        Name = name;
    }

    /// <summary>Device id prefix; the serial number follows ("ecom:0" is the first free adapter).</summary>
    public const string DeviceIdPrefix = "ecom:";

    /// <summary>ECOM adapters to offer in the device list; empty when the driver library is missing.</summary>
    public static IReadOnlyList<DeviceInfo> Discover(Func<string?>? checkLibrary = null, Func<IReadOnlyList<uint>>? findSerials = null)
    {
        if ((checkLibrary ?? EcomDriver.CheckLibrary)() is not null)
            return Array.Empty<DeviceInfo>();

        var serials = (findSerials ?? EcomDriver.FindSerialNumbers)();
        if (serials.Count == 0)
            serials = new uint[] { 0 };
        return serials.Select(sn => new DeviceInfo
        {
            Id = DeviceIdPrefix + sn,
            Name = sn == 0 ? "ECOM CAN adapter (first free)" : $"ECOM S/N {sn}",
            Kind = DeviceKinds.Ecom,
            Protocols = new[] { ProtocolType.J1939 },
            IsSimulated = false,
        }).ToArray();
    }

    /// <summary>The serial number in an ECOM device id, or null when the id is not one.</summary>
    public static uint? SerialFromDeviceId(string id) =>
        id.StartsWith(DeviceIdPrefix, StringComparison.Ordinal) && uint.TryParse(id[DeviceIdPrefix.Length..], out var sn)
            ? sn
            : null;

    public string Name { get; }
    public bool IsConnected => _connected;
    public bool IsSimulated => false;
    public IReadOnlyList<ProtocolType> SupportedProtocols { get; } = new[] { ProtocolType.J1939 };

    // Live data is read on request; nothing is pushed.
#pragma warning disable CS0067
    public event EventHandler<LiveDataUpdateEventArgs>? LiveDataReceived;
#pragma warning restore CS0067

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_protocol != ProtocolType.J1939)
            throw new NotSupportedException($"The ECOM adapter supports J1939 only, not {_protocol}.");
        if (_connected)
            return Task.CompletedTask;
        return Task.Run(() => ConnectCoreAsync(cancellationToken), cancellationToken);
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        foreach (var bitrate in J1939Reads.Bitrates)
        {
            _port.Open(bitrate, listenOnly: true);
            bool heard;
            try
            {
                heard = await J1939Reads.HearsTrafficAsync(_port.Read, _window, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _port.Close();
            }

            if (!heard)
                continue;

            _port.Open(bitrate, listenOnly: false);
            _transport.Reset();
            _connected = true;
            return;
        }

        throw new InvalidOperationException(
            "No J1939 traffic at 250 or 500 kbit/s. Turn the key ON and check the CAN wiring to the ECOM.");
    }

    public async Task DisconnectAsync()
    {
        await _bus.WaitAsync().ConfigureAwait(false);
        try
        {
            _connected = false;
            _port.Close();
            _transport.Reset();
        }
        finally
        {
            _bus.Release();
        }
    }

    public Task<IReadOnlyList<DtcReadout>> ReadDTCsAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(ct => J1939Reads.ReadDtcsAsync(_transport, RequestPgn, _port.Read, _window, ct), cancellationToken);

    public Task ClearDTCsAsync(ClearDTCsParams request, CancellationToken cancellationToken = default)
    {
        DtcClearGuard.RequireConfirmed(request);
        throw new NotSupportedException(
            "Clearing codes over the ECOM is not available yet: the J1939 clear (DM11) has not been verified.");
    }

    public Task<IReadOnlyList<PidValue>> ReadLiveDataAsync(IReadOnlyList<string> pidNames, CancellationToken cancellationToken = default) =>
        OnBusAsync<IReadOnlyList<PidValue>>(async ct =>
        {
            var readings = await J1939Reads.ReadLiveDataAsync(RequestPgn, _port.Read, _window, ct).ConfigureAwait(false);
            return readings
                .Select(r => new PidValue { Name = r.Name, Value = r.Value, Unit = r.Unit, Timestamp = Clock.UtcNow, IsSimulated = false })
                .ToArray();
        }, cancellationToken);

    public Task<FreezeFrameData?> ReadFreezeFrameAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<FreezeFrameData?>(null); // J1939 freeze frames (DM4) are not read in this round

    public Task<VehicleInfo> GetVehicleInfoAsync(CancellationToken cancellationToken = default) =>
        OnBusAsync(async ct => new VehicleInfo
        {
            Vin = await J1939Reads.ReadVinAsync(_transport, RequestPgn, _port.Read, _window, ct).ConfigureAwait(false),
            Protocol = ProtocolType.J1939,
            Ecus = Array.Empty<EcuInfo>(),
        }, cancellationToken);

    /// <summary>Sends a global PGN request (J1939-21) from the tool's source address.</summary>
    private void RequestPgn(uint pgn) =>
        _port.Send(J1939PgnRequest.BuildId(destinationAddress: 0xFF, sourceAddress: ToolSourceAddress), J1939PgnRequest.Encode(pgn));

    /// <summary>One bus operation at a time, off the UI thread.</summary>
    private async Task<T> OnBusAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        await _bus.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_connected)
                throw new InvalidOperationException("The ECOM adapter is not connected.");
            return await Task.Run(() => operation(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _bus.Release();
        }
    }
}
