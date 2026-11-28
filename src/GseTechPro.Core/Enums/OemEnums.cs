namespace GseTechPro.Core.Enums;

/// <summary>
/// Quality tier of an OEM data package (ADR-015 §4). The numeric value is the tier (0–3) used in the
/// manifest's <c>tier</c> field and the UI badge. Higher tiers build on lower ones.
/// </summary>
public enum OemPackageTier
{
    /// <summary>Tier 0 — DTC descriptions only.</summary>
    DescriptionsOnly = 0,

    /// <summary>Tier 1 — plus PID names and units.</summary>
    PidNames = 1,

    /// <summary>Tier 2 — plus ECU addressing and live-data requests.</summary>
    Addressing = 2,

    /// <summary>Tier 3 — plus procedures and actuator/service templates.</summary>
    Procedures = 3,
}

/// <summary>Helpers over <see cref="OemPackageTier"/> for the manifest's integer tier field.</summary>
public static class OemTiers
{
    /// <summary>True when <paramref name="tier"/> is a defined quality tier (0–3).</summary>
    public static bool IsValid(int tier) => tier is >= (int)OemPackageTier.DescriptionsOnly and <= (int)OemPackageTier.Procedures;

    /// <summary>Converts an already-validated integer to its tier. Call <see cref="IsValid"/> first.</summary>
    public static OemPackageTier FromInt(int tier) => (OemPackageTier)tier;

    /// <summary>Short badge text for the UI, e.g. "DTC only", "PIDs", "Addressing", "Procedures".</summary>
    public static string Badge(int tier) => tier switch
    {
        (int)OemPackageTier.DescriptionsOnly => "DTC only",
        (int)OemPackageTier.PidNames => "PIDs",
        (int)OemPackageTier.Addressing => "Addressing",
        (int)OemPackageTier.Procedures => "Procedures",
        _ => "Unknown",
    };
}

/// <summary>
/// Safety classification of a diagnostic service request (ADR-015 §5). The engine classifies a
/// request service id; read-only requests are always allowed, state-changing requests go through the
/// confirmation gate, and anything unknown is refused (whitelist).
/// </summary>
public enum OemServiceSafetyClass
{
    /// <summary>Read-only request; no gate (UDS 0x10, 0x3E, 0x19, 0x22; J1939/J1587 reads).</summary>
    ReadOnly,

    /// <summary>Changes vehicle state; needs capability + policy + warning + confirmation.</summary>
    StateChanging,

    /// <summary>Not in the engine whitelist; always refused.</summary>
    Unknown,
}
