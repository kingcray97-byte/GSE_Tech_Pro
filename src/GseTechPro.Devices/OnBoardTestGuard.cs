using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices;

/// <summary>
/// Confirmation gate for OBD-II service $08 on-board tests, checked by every adapter and by the
/// host before anything reaches the bus (same pattern as <see cref="DtcClearGuard"/>). Only the
/// EVAP leak test (TID $01) can be run; other test IDs are refused.
/// </summary>
public static class OnBoardTestGuard
{
    public const string NotConfirmedMessage =
        "On-board test refused: the technician has not confirmed the test. Nothing was sent to the vehicle.";

    /// <summary>Throws <see cref="HostIpcException"/> unless the request is confirmed and names a test the app can run.</summary>
    public static void RequireConfirmed(OnBoardTestParams? request)
    {
        if (request is null || !request.Confirmed)
            throw new HostIpcException(HostErrorCodes.ConfirmationRequired, NotConfirmedMessage);
        if (request.TestId != ObdOnBoardTestIds.EvapLeakTest)
            throw new HostIpcException(HostErrorCodes.Unsupported,
                $"On-board test ${request.TestId:X2} is not supported. Only the EVAP leak test ($01) can be run.");
    }
}
