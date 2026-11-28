using System.Threading.Channels;
using GseTechPro.Devices.Protocols.IsoTp;

namespace GseTechPro.Devices.Simulator;

/// <summary>
/// In-memory ISO-TP loopback bus used by the simulator. Two <see cref="IsoTpSoftwareTransceiver"/>
/// instances share a pair of unbounded channels so the tool side and the ECU side can exchange
/// ISO-TP frames without any real CAN hardware.
/// </summary>
public sealed class SimulatedIsoTpBus
{
    private readonly Channel<byte[]> _toolToEcu = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _ecuToTool = Channel.CreateUnbounded<byte[]>();

    /// <summary>Creates the tool-side transceiver.</summary>
    public IsoTpSoftwareTransceiver CreateToolTransceiver() => new ToolTransceiver(this);

    /// <summary>Creates the ECU-side transceiver.</summary>
    public IsoTpSoftwareTransceiver CreateEcuTransceiver() => new EcuTransceiver(this);

    private sealed class ToolTransceiver(SimulatedIsoTpBus bus) : IsoTpSoftwareTransceiver
    {
        protected override Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
            => bus._toolToEcu.Writer.WriteAsync(frame.ToArray(), cancellationToken).AsTask();

        protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
            => (await bus._ecuToTool.Reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    }

    private sealed class EcuTransceiver(SimulatedIsoTpBus bus) : IsoTpSoftwareTransceiver
    {
        protected override Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
            => bus._ecuToTool.Writer.WriteAsync(frame.ToArray(), cancellationToken).AsTask();

        protected override async Task<byte[]> ReceiveFrameAsync(CancellationToken cancellationToken)
            => (await bus._toolToEcu.Reader.ReadAsync(cancellationToken).ConfigureAwait(false)).ToArray();
    }
}
