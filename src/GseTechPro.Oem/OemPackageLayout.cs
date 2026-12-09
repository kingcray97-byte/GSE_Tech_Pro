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

    // Format 2 optional sections (ADR-015 §11).
    public const string TopologyFile = "topology.json";
    public const string CodingFile = "coding.json";
    public const string ActuatorsFile = "actuators.json";
    public const string ResetsFile = "resets.json";
    public const string SignalsFile = "signals.json";

    /// <summary>Files that only a format-2 package may carry.</summary>
    public static readonly IReadOnlyList<string> ExtendedFiles = new[] { TopologyFile, CodingFile, ActuatorsFile, ResetsFile, SignalsFile };

    /// <summary>Oldest supported <c>format_version</c> of the manifest.</summary>
    public const int SupportedFormatVersion = 1;

    /// <summary>Newest supported <c>format_version</c>: 2 adds the optional automotive sections.</summary>
    public const int MaxSupportedFormatVersion = 2;

    /// <summary>The format version that introduced <see cref="ExtendedFiles"/>.</summary>
    public const int ExtendedFormatVersion = 2;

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
