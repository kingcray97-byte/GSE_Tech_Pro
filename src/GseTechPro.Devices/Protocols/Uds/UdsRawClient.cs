using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Protocols.IsoTp;

namespace GseTechPro.Devices.Protocols.Uds;

/// <summary>
/// UDS (ISO 14229-1) client over an ISO-TP transport. Decodes negative responses to
/// <see cref="DiagnosticNegativeResponse"/> and retries on response-pending (0x78) until the
/// overall timeout expires. This client does not enforce the safety policy gate itself; use
/// <see cref="PolicyGatedRawChannel"/> to enforce <see cref="UdsPolicy"/> before requests reach
/// the bus.
/// </summary>
public sealed class UdsRawClient
{
    private readonly IsoTpSoftwareTransceiver _transceiver;
    private readonly bool _isSimulated;

    public UdsRawClient(IsoTpSoftwareTransceiver transceiver, bool isSimulated = false)
    {
        _transceiver = transceiver ?? throw new ArgumentNullException(nameof(transceiver));
        _isSimulated = isSimulated;
    }

    /// <summary>Sends a UDS request and returns the decoded response.</summary>
    public async Task<RawDiagnosticResponse> RequestAsync(
        byte[] request,
        int timeoutMs = 3000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Length == 0)
            throw new ArgumentException("UDS request must contain at least a service id.", nameof(request));

        var serviceId = request[0];
        var response = await _transceiver.SendAndReceiveAsync(request, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await DecodeResponseAsync(serviceId, response, timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RawDiagnosticResponse> DecodeResponseAsync(
        byte requestServiceId,
        byte[] response,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);

        while (true)
        {
            if (response.Length >= 3 &&
                response[0] == 0x7F &&
                response[1] == requestServiceId)
            {
                var nrc = response[2];
                if (nrc == UdsNrc.RequestCorrectlyReceivedResponsePending)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        return Negative(requestServiceId, UdsNrc.RequestCorrectlyReceivedResponsePending,
                            UdsNrc.GetName(nrc) ?? $"0x{nrc:X2}");
                    }

                    try
                    {
                        response = await _transceiver.ReceiveAsync((int)remaining.TotalMilliseconds, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return Negative(requestServiceId, UdsNrc.RequestCorrectlyReceivedResponsePending,
                            UdsNrc.GetName(UdsNrc.RequestCorrectlyReceivedResponsePending)!);
                    }
                    continue;
                }

                return Negative(requestServiceId, nrc, UdsNrc.GetName(nrc) ?? $"0x{nrc:X2}");
            }

            return new RawDiagnosticResponse
            {
                Data = response,
                IsNegative = false,
                IsSimulated = _isSimulated,
            };
        }
    }

    private RawDiagnosticResponse Negative(byte serviceId, byte nrc, string name) => new()
    {
        IsNegative = true,
        Negative = new DiagnosticNegativeResponse
        {
            ServiceId = serviceId,
            Nrc = nrc,
            Name = name,
            IsSimulated = _isSimulated,
        },
        IsSimulated = _isSimulated,
    };
}
