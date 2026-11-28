using GseTechPro.Core.Contracts;

namespace GseTechPro.Core.Abstractions;

/// <summary>
/// Validates and opens an OEM data package (`.gseoem` zip, ADR-015) without installing it. Implemented
/// in <c>GseTechPro.Oem</c> (owner: database); the store (<see cref="IOemPackageStore"/>) and the
/// developer-side packager both use it so the checks live in one place.
/// </summary>
public interface IOemPackageLoader
{
    /// <summary>
    /// Validates a package: the zip opens, <c>manifest.json</c> parses, every listed file's SHA-256
    /// matches, the <c>engineApi</c> range is well-formed, and no service id is outside the engine
    /// whitelist (<see cref="UdsServices"/>). Does <b>not</b> mutate or install anything.
    /// </summary>
    OemPackageValidationResult Validate(string packagePath);

    /// <summary>
    /// Validates and fully opens <paramref name="packagePath"/>, returning the parsed manifest and
    /// content. Implementations may load lazily (tablet limits, rule 7) but must expose the parsed
    /// data through <see cref="OemLoadedPackage"/> without blocking the UI thread.
    /// </summary>
    OemLoadedPackage Open(string packagePath);
}
