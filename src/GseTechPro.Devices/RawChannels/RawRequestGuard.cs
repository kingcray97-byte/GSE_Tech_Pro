using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices.RawChannels;

/// <summary>
/// Default-deny check shared by every raw-request entry point that has no way to receive the four
/// safety-gate inputs (package capability, app policy, safety-warning reference, user confirmation):
/// the host IPC <c>send-request</c> handler, the client-side <see cref="HostDiagnosticAdapter"/>,
/// <c>J2534RawChannel</c>, and the simulator channel. Only whitelisted read-only UDS/OBD2 services
/// (<see cref="UdsPolicy.Classify"/> == ReadOnly) pass; state-changing and unknown/non-whitelisted
/// services are refused. The full four-gate decision lives in <see cref="PolicyGatedRawChannel"/>.
/// J1939 PGN request payloads are not classified by <c>payload[0]</c>, so they are not checked here.
/// OBD II modes ($01–$0A) are refused on every UDS/OBD2 raw channel, including mode $04 clear and
/// mode $08 control (ADR-015 §5a): OBD II goes through the built-in adapter path only.
/// </summary>
public static class RawRequestGuard
{
    public const string RefusedName = "policyRefused";

    public static bool IsUdsOrObd2(ProtocolType protocol) => protocol is ProtocolType.UDS or ProtocolType.OBD2;

    /// <summary>
    /// Returns a <c>policyRefused</c> negative response when <paramref name="payload"/> is a
    /// non-read-only service on a UDS/OBD2 channel; otherwise <c>null</c> (the request may proceed).
    /// </summary>
    public static RawDiagnosticResponse? TryRefuse(ProtocolType protocol, byte[] payload, bool isSimulated)
    {
        if (payload is null || payload.Length == 0 || !IsUdsOrObd2(protocol))
            return null;

        if (UdsPolicy.Classify(payload[0]) == OemServiceSafetyClass.ReadOnly)
            return null;

        return new RawDiagnosticResponse
        {
            IsNegative = true,
            Negative = new DiagnosticNegativeResponse
            {
                ServiceId = payload[0],
                Nrc = UdsNrc.ServiceNotSupported,
                Name = RefusedName,
                IsSimulated = isSimulated,
            },
            IsSimulated = isSimulated,
        };
    }
}
