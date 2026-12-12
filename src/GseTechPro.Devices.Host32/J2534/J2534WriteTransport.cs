using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Protocols.Uds;
using GseTechPro.Devices.Writes;

namespace GseTechPro.Devices.Host32.J2534;

/// <summary>
/// Write transport over a J2534 CAN channel (ADR-017). Only <see cref="WriteSession"/> uses it, after its checks.
/// It refuses anything outside <see cref="WriteServiceAllowList"/> itself, and holds the adapter's bus lock for each
/// request so a live-data poll cannot take the ECU's answer.
/// </summary>
internal sealed class J2534WriteTransport : IVehicleWriteTransport
{
    private readonly J2534PassThru _passThru;
    private readonly uint _channelId;
    private readonly uint _requestId;
    private readonly uint _responseId;
    private readonly bool _isExtended;
    private readonly SemaphoreSlim _bus;
    private readonly Func<bool> _isConnected;

    public J2534WriteTransport(
        J2534PassThru passThru, uint channelId, uint requestId, uint responseId, bool isExtended, SemaphoreSlim bus, Func<bool> isConnected)
    {
        _passThru = passThru;
        _channelId = channelId;
        _requestId = requestId;
        _responseId = responseId;
        _isExtended = isExtended;
        _bus = bus;
        _isConnected = isConnected;
    }

    public bool IsSimulated => false;

    public async Task<RawDiagnosticResponse> RequestAsync(byte[] payload, int timeoutMs, CancellationToken cancellationToken = default)
    {
        WriteServiceAllowList.Require(payload);
        await _bus.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_isConnected())
                throw new InvalidOperationException("Not connected to a J2534 device.");
            var transceiver = new J2534IsoTpTransceiver(_passThru, _channelId, _requestId, _responseId, _isExtended);
            return await new UdsRawClient(transceiver).RequestAsync(payload, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _bus.Release();
        }
    }
}
