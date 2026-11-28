using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Core.Abstractions;

/// <summary>
/// Safety policy for raw diagnostic service requests (ADR-015 §5). The engine classifies a UDS
/// service id (read-only / state-changing / unknown) and checks the gate before any bus write. The
/// pure logic is <see cref="UdsPolicy"/>; this interface lets the host, the app, and the package
/// validator share one injected policy (and lets tests substitute one). Implementations should simply
/// delegate to <see cref="UdsPolicy"/> unless a bespoke policy is required.
/// </summary>
public interface IUdsServicePolicy
{
    /// <summary>Classifies a service id (see <see cref="UdsPolicy.Classify"/>).</summary>
    OemServiceSafetyClass Classify(byte serviceId);

    /// <summary>Evaluates the gate for a request (see <see cref="UdsPolicy.Check"/>).</summary>
    UdsPolicyDecision Check(UdsPolicyRequest request);
}
