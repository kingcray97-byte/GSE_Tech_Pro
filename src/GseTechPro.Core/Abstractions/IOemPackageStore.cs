using GseTechPro.Core.Contracts;

namespace GseTechPro.Core.Abstractions;

/// <summary>
/// Lifecycle of installed OEM data packages (`.gseoem`, ADR-015). Owns install (unpack to a versioned
/// directory, verify hashes, keep the previous version, build the SQLite FTS5 index), listing, removal,
/// rollback, and a reload signal so the app can re-resolve modules without restarting. Implemented in
/// <c>GseTechPro.Oem</c> (owner: database); the app consumes this interface only.
/// </summary>
public interface IOemPackageStore
{
    /// <summary>Installed packages (one active version per id, plus any kept previous version).</summary>
    IReadOnlyList<OemPackageInfo> List();

    /// <summary>The active package for <paramref name="packageId"/>, or null when not installed.</summary>
    OemPackageInfo? Get(string packageId);

    /// <summary>
    /// Validates and installs the package at <paramref name="packagePath"/> (a <c>.gseoem</c> zip).
    /// On success the new version becomes active and the previous version is kept for rollback. Throws
    /// (or returns a failure) on a bad hash, bad schema, or incompatible <c>engineApi</c> range.
    /// </summary>
    Task<OemPackageInfo> InstallAsync(string packagePath, CancellationToken cancellationToken = default);

    /// <summary>Deactivates (soft-removes) <paramref name="packageId"/>; the directory is kept (rule 10).</summary>
    Task RemoveAsync(string packageId, CancellationToken cancellationToken = default);

    /// <summary>Re-activates the previous version of <paramref name="packageId"/>. No-op when none exists.</summary>
    Task RollbackAsync(string packageId, CancellationToken cancellationToken = default);

    /// <summary>Raised after any install/remove/rollback/reload so the app can re-resolve modules.</summary>
    event EventHandler<OemPackagesChangedEventArgs>? PackagesChanged;
}
