using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Abstractions;

/// <summary>
/// Raw request/response diagnostic channel to one ECU, behind the same boundary as
/// <see cref="IDiagnosticAdapter"/> (in-process simulator, or the 32-bit device host over named pipes).
/// This is the low-level path OEM packages use for tier-2+ live data and gated service/actuator
/// requests (ADR-015). It deliberately exposes <b>bytes</b>, not typed PIDs: decoding/scaling is the
/// caller's job (or the engine's), and the safety gate (<see cref="IUdsServicePolicy"/>) is checked
/// <em>before</em> any request reaches the bus.
/// </summary>
public interface IRawDiagnosticChannel
{
    /// <summary>Protocols this channel implementation can open.</summary>
    IReadOnlyList<ProtocolType> SupportedProtocols { get; }

    /// <summary>True when this channel serves simulated data rather than real hardware.</summary>
    bool IsSimulated { get; }

    /// <summary>
    /// Opens a channel to the ECU described by <paramref name="addressing"/> and returns a handle to
    /// use with <see cref="SendRequestAsync"/>/<see cref="CloseAsync"/>. Throws when the device or
    /// protocol is unavailable.
    /// </summary>
    Task<DiagnosticChannelHandle> OpenChannelAsync(
        DiagnosticChannelAddressing addressing,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a raw request <paramref name="payload"/> on <paramref name="channel"/> and awaits a single
    /// response, or a decoded negative response (NRC). <paramref name="timeoutMs"/> bounds the wait;
    /// the caller must handle the "response pending" (0x78) retry itself or via the engine. Throws on
    /// timeout/device error.
    /// </summary>
    Task<RawDiagnosticResponse> SendRequestAsync(
        DiagnosticChannelHandle channel,
        byte[] payload,
        int timeoutMs,
        CancellationToken cancellationToken = default);

    /// <summary>Closes <paramref name="channel"/>. Idempotent.</summary>
    Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default);
}
