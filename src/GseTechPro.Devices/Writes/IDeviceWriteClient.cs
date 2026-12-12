using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>App side of the write path: an adapter that can ask the 32-bit host to carry out a gated write (ADR-017).</summary>
public interface IDeviceWriteClient
{
    Task<PrepareWriteResult> PrepareWriteAsync(DiagnosticChannelHandle channel, OemRecordRef record, CancellationToken cancellationToken = default);

    Task<SendWriteResult> SendWriteAsync(
        DiagnosticChannelHandle channel, OemRecordRef record, byte[] payload, WriteApproval approval, CancellationToken cancellationToken = default);
}
