using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Ipc;

/// <summary>
/// Implemented by an <see cref="IDiagnosticAdapter"/> that can open a low-level
/// <see cref="IRawDiagnosticChannel"/> for tier-2+ OEM requests (ADR-015).
/// </summary>
public interface IRawChannelSource
{
    /// <summary>Opens a raw channel to one ECU on this adapter.</summary>
    Task<IRawDiagnosticChannel> OpenRawChannelAsync(DiagnosticChannelAddressing addressing, CancellationToken cancellationToken = default);
}
