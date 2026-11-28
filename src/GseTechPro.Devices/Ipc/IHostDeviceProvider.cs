using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices.Ipc;

/// <summary>
/// Host-side source of devices the 32-bit device host can drive. Round 1 backs this with the
/// simulator (<see cref="SimulatorDeviceProvider"/>). Round 2 adds a vendor-backed implementation in
/// <c>GseTechPro.Devices.Host32</c> that loads the x86 J2534/RP1210 DLLs and is injected into
/// <see cref="HostServer"/> by the host's entry point.
/// </summary>
public interface IHostDeviceProvider
{
    /// <summary>Devices the host can currently connect (installed/attached + the simulator).</summary>
    Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates and connects an adapter for the requested device/protocol.</summary>
    /// <exception cref="HostIpcException">Mapped to a <c>HostErrorCodes</c> value when the device or
    /// protocol is unknown/unsupported.</exception>
    Task<IDiagnosticAdapter> ConnectAsync(string deviceId, ProtocolType? protocol, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a raw diagnostic channel on the connected <paramref name="adapter"/>. The default
    /// implementation fails with <see cref="HostErrorCodes.Unsupported"/>; adapters that support raw
    /// requests override this by implementing <see cref="IRawChannelSource"/>.
    /// </summary>
    Task<IRawDiagnosticChannel> OpenChannelAsync(IDiagnosticAdapter adapter, DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default)
        => OpenChannelDefaultAsync(adapter, addressing, cancellationToken);

    private static async Task<IRawDiagnosticChannel> OpenChannelDefaultAsync(IDiagnosticAdapter adapter, DiagnosticChannelAddressing addressing, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        if (adapter is IRawChannelSource source)
            return await source.OpenRawChannelAsync(addressing, cancellationToken).ConfigureAwait(false);
        throw new HostIpcException(HostErrorCodes.Unsupported, "Raw diagnostic channels are not supported by this device.");
    }
}
