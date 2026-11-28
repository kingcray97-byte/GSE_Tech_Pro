namespace GseTechPro.App.ViewModels;

/// <summary>
/// Controller-only connections for the Heavy Duty Engine / Trans / ABS sidebar actions. The technician connects
/// the VCI straight to one controller (engine ECM, transmission TCM or ABS ECU) instead of the whole truck, so
/// the selector lists component manufacturers and controller families, not vehicle years / makes / models.
/// Truck keeps the full vehicle cascade. Every manufacturer ends with <see cref="OtherControllerText"/> so an
/// unlisted controller can still be connected with generic diagnostics.
/// </summary>
public static class ControllerCatalog
{
    public const string EngineSystem = "Engine";
    public const string TransSystem = "Trans";
    public const string AbsSystem = "ABS";

    /// <summary>Last entry of every manufacturer: connect with generic (J1939 / J1708) diagnostics.</summary>
    public const string OtherControllerText = "Other / not listed";

    public sealed record Manufacturer(string Name, IReadOnlyList<string> Controllers);

    private static readonly IReadOnlyList<Manufacturer> Engines = new[]
    {
        new Manufacturer("Cummins", new[] { "X15", "X12", "L9", "B6.7", "ISX15", "ISX12", "ISL9", "ISB6.7", "ISM", "ISC" }),
        new Manufacturer("Detroit Diesel", new[] { "DD15", "DD13", "DD16", "DD8", "DD5", "Series 60" }),
        new Manufacturer("PACCAR", new[] { "MX-13", "MX-11", "PX-9", "PX-7" }),
        new Manufacturer("Volvo / Mack", new[] { "Volvo D13", "Volvo D11", "Volvo D16", "Mack MP8", "Mack MP7", "Mack MP10" }),
        new Manufacturer("International", new[] { "S13", "A26", "N13", "MaxxForce 13", "MaxxForce 7", "DT466" }),
        new Manufacturer("Isuzu & Hino", new[] { "Isuzu 4HK1", "Isuzu 6HK1", "Isuzu 4JJ1", "Hino J05", "Hino J08", "Hino A09" }),
        new Manufacturer("Caterpillar", new[] { "C15", "C13", "C9", "C7" }),
        new Manufacturer("Mercedes-Benz", new[] { "MBE 900", "MBE 4000" }),
    };

    private static readonly IReadOnlyList<Manufacturer> Transmissions = new[]
    {
        new Manufacturer("Allison", new[] { "1000/2000 Series", "3000/4000 Series", "TC10" }),
        new Manufacturer("Eaton", new[] { "Endurant", "Endurant HD", "UltraShift PLUS", "Fuller Advantage", "AutoShift" }),
        new Manufacturer("Dana", new[] { "Spicer Electrified e-Drive", "TM4 SUMO" }),
        new Manufacturer("ZF Friedrichshafen", new[] { "TraXon", "AS Tronic", "EcoLife", "PowerLine" }),
        new Manufacturer("Volvo / Mack", new[] { "Volvo I-Shift", "Mack mDRIVE" }),
        new Manufacturer("Detroit", new[] { "DT12" }),
        new Manufacturer("Voith", new[] { "DIWA" }),
    };

    private static readonly IReadOnlyList<Manufacturer> AbsControllers = new[]
    {
        new Manufacturer("Bendix", new[] { "EC-80", "EC-60", "EC-30", "TABS-6 (trailer)" }),
        new Manufacturer("ZF WABCO", new[] { "E-Version", "D-Version", "TCS II", "Trailer EBS" }),
        new Manufacturer("Meritor", new[] { "Meritor WABCO E-Version", "Meritor WABCO D-Version" }),
        new Manufacturer("Haldex", new[] { "EB+ Gen 4", "EB+ Gen 3", "PLC trailer ABS" }),
        new Manufacturer("Denso & Advics", new[] { "Hydraulic ABS", "Hydraulic ABS with ESC" }),
        new Manufacturer("Continental", new[] { "MK100", "MK60" }),
        new Manufacturer("Knorr-Bremse", new[] { "EBS", "ABS" }),
    };

    /// <summary>True for the systems that use a controller-only connection (Engine / Trans / ABS, not Truck).</summary>
    public static bool IsControllerOnly(string? systemName) => GetManufacturers(systemName).Count > 0;

    /// <summary>Manufacturers for <paramref name="systemName"/>; empty for Truck, <c>null</c> or unknown names.</summary>
    public static IReadOnlyList<Manufacturer> GetManufacturers(string? systemName) => systemName switch
    {
        EngineSystem => Engines,
        TransSystem => Transmissions,
        AbsSystem => AbsControllers,
        _ => Array.Empty<Manufacturer>(),
    };

    /// <summary>Dialog title, e.g. "Connect to Engine Controller".</summary>
    public static string BuildTitle(string systemName) => $"Connect to {ControllerNoun(systemName)}";

    /// <summary>Header of the second list: Engines / Transmissions / ABS Controllers.</summary>
    public static string ControllersHeader(string? systemName) => systemName switch
    {
        EngineSystem => "Engines",
        TransSystem => "Transmissions",
        AbsSystem => "ABS Controllers",
        _ => "Controllers",
    };

    /// <summary>How to wire the VCI for a controller-only connection.</summary>
    public static string ConnectionHint(string? systemName) => systemName switch
    {
        EngineSystem => "Controller-only connection: connect the VCI directly to the engine ECM (or its diagnostic connector). No vehicle year is needed.",
        TransSystem => "Controller-only connection: connect the VCI directly to the transmission TCM (or its diagnostic connector). No vehicle year is needed.",
        AbsSystem => "Controller-only connection: connect the VCI directly to the ABS controller. Tractor and trailer ABS each need their own connection. No vehicle year is needed.",
        _ => "",
    };

    private static string ControllerNoun(string systemName) => systemName switch
    {
        EngineSystem => "Engine Controller",
        TransSystem => "Transmission Controller",
        AbsSystem => "ABS Controller",
        _ => $"{systemName} Controller",
    };
}
