using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Devices.Protocols.Uds;

/// <summary>
/// Engine-side implementation of <see cref="IUdsServicePolicy"/> (ADR-015 §5). Delegates to the
/// pure <see cref="UdsPolicy"/> in Core so the host, the app, and tests all share the same rules.
/// </summary>
public sealed class UdsServicePolicy : IUdsServicePolicy
{
    /// <summary>Shared singleton; the policy is stateless and pure.</summary>
    public static UdsServicePolicy Instance { get; } = new();

    public OemServiceSafetyClass Classify(byte serviceId) => UdsPolicy.Classify(serviceId);

    public UdsPolicyDecision Check(UdsPolicyRequest request) => UdsPolicy.Check(request);
}
