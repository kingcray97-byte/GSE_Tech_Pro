using GseTechPro.Core.Contracts;

namespace GseTechPro.Oem;

/// <summary>On-disk layout names of a `.gseoem` package (ADR-015 §1) and the engine API version.</summary>
public static class OemPackageLayout
{
    public const string ManifestFile = "manifest.json";
    public const string EcusFile = "ecus.json";
    public const string DtcsFile = "dtcs.json";
    public const string PidsFile = "pids.json";
    public const string ServicesFile = "services.json";
    public const string VehiclesFile = "vehicles.json";
    public const string ProceduresDirectory = "procedures";
    public const string StringsDirectory = "strings";

    /// <summary>Supported <c>format_version</c> of the manifest.</summary>
    public const int SupportedFormatVersion = 1;

    /// <summary>Default package root: <c>%ProgramData%\GseTechPro\oem</c>.</summary>
    public static string DefaultRootPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GseTechPro", "oem");

    /// <summary>
    /// The engine API version this build advertises. Derived from the host protocol
    /// (<c>major.minor</c>); injectable everywhere it is used so tests and later engine bumps do not
    /// need a rebuild of the loader.
    /// </summary>
    public static SemanticVersion CurrentEngineApiVersion { get; } =
        new(HostProtocol.Version, HostProtocol.MinorVersion, 0);
}
