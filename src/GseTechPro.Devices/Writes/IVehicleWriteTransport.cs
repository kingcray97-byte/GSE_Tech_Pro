using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>
/// Sends the services a <see cref="WriteSession"/> needs to one ECU (ADR-017 §1). Only <see cref="WriteSession"/>
/// may use it; the raw channels stay read-only. Implementations refuse any payload outside
/// <see cref="WriteServiceAllowList"/> before touching the bus.
/// </summary>
public interface IVehicleWriteTransport
{
    bool IsSimulated { get; }

    /// <exception cref="TimeoutException">The ECU did not answer in time.</exception>
    Task<RawDiagnosticResponse> RequestAsync(byte[] payload, int timeoutMs, CancellationToken cancellationToken = default);
}

/// <summary>Implemented by host-side adapters that can carry out writes.</summary>
public interface IVehicleWriteTransportSource
{
    /// <summary>Opens the write transport to one ECU. Both CAN ids must be given; no default is assumed.</summary>
    IVehicleWriteTransport OpenWriteTransport(DiagnosticChannelAddressing addressing);
}

/// <summary>The complete list of requests a write transport may send in the current rollout phase (ADR-017 §9).</summary>
public static class WriteServiceAllowList
{
    public static bool IsAllowed(byte[] payload) => payload is
        [UdsServices.EcuReset, >= 0x01 and <= 0x7F] or
        // Routine control: start and stop of one routine.
        [UdsServices.RoutineControl, 0x01 or 0x02, _, _, ..] or
        // I/O control by DID: return control, reset to default, freeze, short-term adjustment.
        [UdsServices.InputOutputControlByIdentifier, _, _, <= 0x03, ..] or
        [UdsServices.TesterPresent, 0x00] or
        [UdsServices.DiagnosticSessionControl, 0x01 or (>= 0x03 and <= 0x7F)];

    public static void Require(byte[] payload)
    {
        if (!IsAllowed(payload))
            throw new InvalidOperationException("This request is not enabled for real vehicles.");
    }
}
