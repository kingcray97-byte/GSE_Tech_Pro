using System.Collections.Concurrent;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices.RawChannels;

/// <summary>
/// Decorator that makes any real-device <see cref="IRawDiagnosticChannel"/> read-only: only
/// whitelisted read-only UDS/OBD2 services (<see cref="RawRequestGuard"/>) are forwarded, everything
/// else gets a <c>policyRefused</c> negative response without touching the inner channel. It has no
/// enable knob: the four safety-gate inputs never reach real-device code, so real hardware stays
/// fail-closed. Only <c>SimulatedRawChannel</c> has an explicit opt-in (simulator-only, responses
/// flagged simulated).
///
/// The protocol requested at open time is remembered per channel, so a forged handle cannot downgrade
/// a UDS channel to an unclassified protocol.
/// </summary>
public sealed class ReadOnlyRawChannel : IRawDiagnosticChannel
{
    private readonly IRawDiagnosticChannel _inner;
    private readonly ConcurrentDictionary<string, ProtocolType> _openedAs = new(StringComparer.Ordinal);

    public ReadOnlyRawChannel(IRawDiagnosticChannel inner) =>
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public IReadOnlyList<ProtocolType> SupportedProtocols => _inner.SupportedProtocols;

    public bool IsSimulated => _inner.IsSimulated;

    public async Task<DiagnosticChannelHandle> OpenChannelAsync(
        DiagnosticChannelAddressing addressing,
        CancellationToken cancellationToken = default)
    {
        var handle = await _inner.OpenChannelAsync(addressing, cancellationToken).ConfigureAwait(false);
        _openedAs[handle.ChannelId] = addressing.Protocol;
        return handle;
    }

    public Task<RawDiagnosticResponse> SendRequestAsync(
        DiagnosticChannelHandle channel,
        byte[] payload,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var isSimulated = _inner.IsSimulated;
        var refusal = (_openedAs.TryGetValue(channel.ChannelId, out var opened)
                ? RawRequestGuard.TryRefuse(opened, payload, isSimulated)
                : null)
            ?? RawRequestGuard.TryRefuse(channel.Protocol, payload, isSimulated);
        if (refusal is not null)
            return Task.FromResult(refusal);

        return _inner.SendRequestAsync(channel, payload, timeoutMs, cancellationToken);
    }

    public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default)
    {
        _openedAs.TryRemove(channel.ChannelId, out _);
        return _inner.CloseAsync(channel, cancellationToken);
    }
}
