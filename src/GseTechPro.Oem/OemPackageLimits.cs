namespace GseTechPro.Oem;

/// <summary>
/// Size guards applied while validating and unpacking a package (zip-bomb defence). The defaults are
/// sized for an 8 GB tablet: the largest JSON file is parsed into managed objects, so per-file and
/// total caps are far below available memory. Header-declared sizes are never trusted; reads are
/// capped while streaming.
/// </summary>
public sealed record OemPackageLimits
{
    /// <summary>Default limits.</summary>
    public static OemPackageLimits Default { get; } = new();

    /// <summary>Maximum number of zip entries (files + directories). Default 5000, matching the packager:
    /// the GM package alone carries about 2,900 procedure files.</summary>
    public int MaxEntries { get; init; } = 5000;

    /// <summary>Maximum uncompressed size of one file (bytes). Default 64 MiB.</summary>
    public long MaxFileBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Maximum total uncompressed size of the package (bytes). Default 256 MiB.</summary>
    public long MaxTotalBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Maximum <c>manifest.json</c> size (bytes). Default 4 MiB.</summary>
    public long MaxManifestBytes { get; init; } = 4L * 1024 * 1024;

    /// <summary>Maximum uncompressed/compressed ratio, applied to files larger than 1 MiB.</summary>
    public double MaxCompressionRatio { get; init; } = 500;
}

/// <summary>Options for <see cref="OemPackageStore.InstallAsync(string, OemInstallOptions, CancellationToken)"/>.</summary>
public sealed record OemInstallOptions
{
    /// <summary>Default options (downgrades refused).</summary>
    public static OemInstallOptions Default { get; } = new();

    /// <summary>Permit installing a version lower than the active one (explicit technician/admin action).</summary>
    public bool AllowDowngrade { get; init; }
}
