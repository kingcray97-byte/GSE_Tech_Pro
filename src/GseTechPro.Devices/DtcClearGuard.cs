using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices;

/// <summary>
/// Single check every <see cref="Core.Abstractions.IDiagnosticAdapter.ClearDTCsAsync"/> implementation
/// and the host's <c>clear-dtcs</c> handler run before touching the bus. Clearing codes erases the MIL,
/// active/pending codes, freeze frame and readiness monitors, so it needs the technician's confirmation.
/// </summary>
public static class DtcClearGuard
{
    /// <summary>Message used when a clear arrives without confirmation.</summary>
    public const string NotConfirmedMessage =
        "Clear DTCs refused: the technician has not confirmed the clear. No codes were cleared.";

    /// <summary>Throws <see cref="HostIpcException"/> (<see cref="HostErrorCodes.ConfirmationRequired"/>) unless confirmed.</summary>
    public static void RequireConfirmed(ClearDTCsParams? request)
    {
        if (request is null || !request.Confirmed)
            throw new HostIpcException(HostErrorCodes.ConfirmationRequired, NotConfirmedMessage);
    }
}
