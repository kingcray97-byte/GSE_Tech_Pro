using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices.Protocols.Uds;

namespace GseTechPro.Devices.RawChannels;

/// <summary>
/// Decorator around an <see cref="IRawDiagnosticChannel"/> that enforces the UDS safety policy
/// (<see cref="UdsPolicy"/>) before any request reaches the bus. The base policy request (package
/// capabilities, app policy switch, safety-warning flag, user confirmation) is supplied once; the
/// service id is taken from each outgoing payload.
///
/// This lets the OEM layer hold the gate inputs while the engine applies them uniformly, without
/// changing the Core <see cref="IRawDiagnosticChannel"/> contract.
/// </summary>
public sealed class PolicyGatedRawChannel : IRawDiagnosticChannel
{
    private readonly IRawDiagnosticChannel _inner;
    private readonly IUdsServicePolicy _policy;
    private readonly UdsPolicyRequest _baseRequest;

    public PolicyGatedRawChannel(
        IRawDiagnosticChannel inner,
        UdsPolicyRequest baseRequest,
        IUdsServicePolicy? policy = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _policy = policy ?? UdsServicePolicy.Instance;
        _baseRequest = baseRequest;
    }

    public IReadOnlyList<ProtocolType> SupportedProtocols => _inner.SupportedProtocols;

    public bool IsSimulated => _inner.IsSimulated;

    public Task<DiagnosticChannelHandle> OpenChannelAsync(
        DiagnosticChannelAddressing addressing,
        CancellationToken cancellationToken = default)
        => _inner.OpenChannelAsync(addressing, cancellationToken);

    public async Task<RawDiagnosticResponse> SendRequestAsync(
        DiagnosticChannelHandle channel,
        byte[] payload,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0)
            throw new ArgumentException("Request payload must contain at least a service id.", nameof(payload));

        var serviceId = payload[0];
        var request = _baseRequest with { ServiceId = serviceId };
        var decision = _policy.Check(request);

        if (!decision.Allowed)
        {
            return new RawDiagnosticResponse
            {
                IsNegative = true,
                Negative = new DiagnosticNegativeResponse
                {
                    ServiceId = serviceId,
                    Nrc = UdsNrc.ServiceNotSupported,
                    Name = "policyRefused",
                    IsSimulated = _inner.IsSimulated,
                },
                IsSimulated = _inner.IsSimulated,
            };
        }

        return await _inner.SendRequestAsync(channel, payload, timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public Task CloseAsync(DiagnosticChannelHandle channel, CancellationToken cancellationToken = default)
        => _inner.CloseAsync(channel, cancellationToken);
}
