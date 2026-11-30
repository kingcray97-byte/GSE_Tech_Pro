using GseTechPro.Core.Abstractions;
using GseTechPro.Oem;

namespace GseTechPro.App.Services;

/// <summary>
/// App-side composition of the OEM data-package system (ADR-015): the package store, the loader that keeps
/// the module registry in step with it, and the vehicle catalog that includes package vehicles.
/// <para><see cref="Bootstrap"/> never throws. A missing, unreadable or invalid package directory only
/// means no packages are loaded: the error is kept in <see cref="StartupError"/> and the generic module
/// still handles every vehicle.</para>
/// </summary>
public sealed class OemPackageServices : IDisposable
{
    /// <summary>Overrides the package root (tests, simulator runs). Default: %ProgramData%\GseTechPro\oem.</summary>
    public const string RootEnvironmentVariable = "GSETECHPRO_OEM_ROOT";

    private readonly OemPackageRegistryLoader? _loader;

    private OemPackageServices(
        IOemModuleRegistry registry,
        IVehicleCatalog vehicleCatalog,
        OemPackageStore? store,
        OemPackageRegistryLoader? loader,
        string? rootPath,
        string? startupError)
    {
        Registry = registry;
        VehicleCatalog = vehicleCatalog;
        Store = store;
        _loader = loader;
        RootPath = rootPath;
        StartupError = startupError;
    }

    /// <summary>The registry the package set and the generic module were registered in (in that order).</summary>
    public IOemModuleRegistry Registry { get; }

    /// <summary>The vehicle catalog to hand to the selector: package vehicles merged into the seeded catalog.</summary>
    public IVehicleCatalog VehicleCatalog { get; }

    /// <summary>The package store, or null when it could not be opened (see <see cref="StartupError"/>).</summary>
    public OemPackageStore? Store { get; }

    /// <summary>The package root in use (null when the store could not be opened).</summary>
    public string? RootPath { get; }

    /// <summary>Why packages are unavailable, or null.</summary>
    public string? StartupError { get; }

    /// <summary>
    /// Folder of packages that ship with the app (setup fills <c>{app}\oem-packages</c>); installed into the
    /// store at startup by <see cref="OemBundledPackageSync"/>. Settable for tests.
    /// </summary>
    public string BundledPackagesPath { get; set; } = OemBundledPackageSync.DefaultBundledPath;

    /// <summary>The package module set, or null when the store could not be opened.</summary>
    public PackageOemModuleSet? Modules => _loader?.Modules;

    /// <summary>Reads the package root override from the environment (blank = none).</summary>
    public static string? ReadRootOverrideFromEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(RootEnvironmentVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>
    /// Opens the store, registers the package set <b>before</b> the generic module (the generic module is
    /// always registered, and always last), and wraps <paramref name="innerCatalog"/>.
    /// </summary>
    /// <param name="registry">The app's module registry.</param>
    /// <param name="innerCatalog">The seeded vehicle catalog to decorate.</param>
    /// <param name="rootOverride">Package root; null = <see cref="RootEnvironmentVariable"/>, then the ProgramData default.</param>
    /// <param name="log">Receives a one-line message when startup falls back to the generic module.</param>
    public static OemPackageServices Bootstrap(
        IOemModuleRegistry registry,
        IVehicleCatalog innerCatalog,
        string? rootOverride = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(innerCatalog);

        OemPackageStore? store = null;
        OemPackageRegistryLoader? loader = null;
        var catalog = innerCatalog;
        string? error = null;
        try
        {
            store = new OemPackageStore(rootOverride ?? ReadRootOverrideFromEnvironment());
            loader = new OemPackageRegistryLoader(store, registry);
            loader.Initialize();
            catalog = new PackageVehicleCatalog(innerCatalog, new OemPackageVehicleProvider(store));
        }
        catch (Exception ex)
        {
            error = $"OEM packages are unavailable: {ex.Message}";
            log?.Invoke($"{error} Continuing with generic diagnostics.");
            loader?.Dispose();
            loader = null;
            store = null;
            catalog = innerCatalog;
        }
        finally
        {
            // Specific modules register before this; the generic fallback is always last.
            registry.Register(new GenericOemModule());
        }

        return new OemPackageServices(registry, catalog, store, loader, store?.RootPath, error);
    }

    public void Dispose() => _loader?.Dispose();
}
