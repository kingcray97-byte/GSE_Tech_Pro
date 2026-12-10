using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.App.Services;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Oem;
using Microsoft.UI.Xaml;

namespace GseTechPro.App.ViewModels;

// OEM data packages (ADR-015): the active package is shown next to the vehicle, DTC rows prefer its text,
// and Settings › OEM packages installs / removes / rolls back packages. Read-only: no state-changing UDS
// service is reachable from here.
public sealed partial class MainShellViewModel
{
    /// <summary>How many validation errors the Settings card lists before it says "and N more".</summary>
    public const int MaxShownOemPackageErrors = 20;

    private OemPackageServices? _oemPackages;

    /// <summary>The OEM package services (store, registry loader, catalog), or null when none were provided.</summary>
    public OemPackageServices? OemPackages => _oemPackages;

    /// <summary>The package session that describes the active vehicle's DTCs, or null.</summary>
    public OemPackageSession? ActiveOemPackageSession { get; private set; }

    /// <summary>"OEM package: Allison … v1.0.0 (DTC only)"; empty when no package applies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveOemPackageVisibility))]
    private string _activeOemPackageLabel = "";

    public Visibility ActiveOemPackageVisibility =>
        string.IsNullOrWhiteSpace(ActiveOemPackageLabel) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Installed packages for Settings › OEM packages.</summary>
    public ObservableCollection<OemPackageRowViewModel> InstalledOemPackages { get; } = new();

    /// <summary>Validation errors of the last rejected install (one line each).</summary>
    public ObservableCollection<string> OemPackageErrors { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemPackagesStatusVisibility))]
    private string _oemPackagesStatusMessage = "";

    public Visibility OemPackagesStatusVisibility =>
        string.IsNullOrWhiteSpace(OemPackagesStatusMessage) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility NoOemPackagesVisibility =>
        InstalledOemPackages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility OemPackageErrorsVisibility =>
        OemPackageErrors.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Where packages are kept, for the Settings card.</summary>
    public string OemPackagesRootText => _oemPackages?.RootPath is { } root
        ? $"Package folder: {root}"
        : "OEM packages are not available on this tablet.";

    /// <summary>Set by MainWindow: file picker for a .gseoem file (null = cancelled).</summary>
    public Func<Task<string?>>? PickOemPackageFileAsync { get; set; }

    private void InitializeOemPackages(OemPackageServices? services)
    {
        _oemPackages = services;
        InstalledOemPackages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(NoOemPackagesVisibility));
        OemPackageErrors.CollectionChanged += (_, _) => OnPropertyChanged(nameof(OemPackageErrorsVisibility));
        InitializeOemPackageManager();

        if (services?.Store is { } store)
            store.PackagesChanged += OnOemPackagesChanged;
        else if (services?.StartupError is { } error)
        {
            OemPackagesStatusMessage = error;
            AppendDiagnosticLog(error);
        }

        RefreshInstalledOemPackages();
    }

    private void DetachOemPackages()
    {
        if (_oemPackages?.Store is { } store)
            store.PackagesChanged -= OnOemPackagesChanged;
    }

    /// <summary>
    /// Installs the packages that came with this version of the app (new ones, and newer versions of ones in
    /// use; never one the technician removed or rolled back). Runs in the background at startup; never throws.
    /// </summary>
    public async Task<OemBundledSyncResult> SyncBundledOemPackagesAsync()
    {
        if (_oemPackages?.Store is not { } store)
            return OemBundledSyncResult.Empty;

        OemBundledSyncResult result;
        try
        {
            result = await OemBundledPackageSync.SyncAsync(store, _oemPackages.BundledPackagesPath);
        }
        catch (Exception ex)
        {
            AppendDiagnosticLog($"Bundled OEM packages were not checked: {ex.Message}");
            return OemBundledSyncResult.Empty;
        }

        RunOnUiThreadForOem(() =>
        {
            foreach (var install in result.Installed)
                AppendDiagnosticLog($"Installed bundled OEM package {install.Name} v{install.Version}.");
            foreach (var problem in result.Problems)
                AppendDiagnosticLog($"Bundled OEM package not installed ({Path.GetFileName(problem.SourcePath)}): {problem.Message}");

            if (result.Installed.Count > 0 || result.Problems.Count > 0)
            {
                var installed = result.Installed.Count switch
                {
                    0 => "",
                    1 => "Installed 1 OEM package that came with this version.",
                    var n => $"Installed {n} OEM packages that came with this version.",
                };
                var problems = result.Problems.Count == 0
                    ? ""
                    : $" {result.Problems.Count} bundled package file{(result.Problems.Count == 1 ? "" : "s")} could not be installed (see the diagnostic log); the packages in use were not changed.";
                OemPackagesStatusMessage = (installed + problems).Trim();
                RefreshInstalledOemPackages();
            }
        });
        return result;
    }

    /// <summary>Re-reads the installed package list into <see cref="InstalledOemPackages"/> (cheap: manifests only).</summary>
    public void RefreshInstalledOemPackages()
    {
        InstalledOemPackages.Clear();
        if (_oemPackages?.Store is { } store)
        {
            foreach (var row in OemPackageRowViewModel.Build(store.List()))
                InstalledOemPackages.Add(row);
        }

        RefreshOemPackageManagerList();
    }

    private void OnOemPackagesChanged(object? sender, OemPackagesChangedEventArgs e) =>
        RunOnUiThreadForOem(() =>
        {
            // The vehicle selector re-reads package vehicles the next time it opens.
            _vehicleCatalogLoaded = false;
            RefreshInstalledOemPackages();

            // A session whose package version is no longer active must stop describing DTCs.
            if (ActiveOemPackageSession is { } session &&
                _oemPackages?.Store is { } store &&
                !store.List().Any(i => i.IsActive && i.Id == session.PackageId && i.Version == session.Version))
            {
                ClearActiveOemPackage();
                if (_lastDtcs.Count > 0)
                    RebuildDtcRows();
            }
        });

    private void RunOnUiThreadForOem(Action action)
    {
        if (_dispatcherQueue is null || _dispatcherQueue.HasThreadAccess)
            action();
        else
            _dispatcherQueue.TryEnqueue(() => action());
    }

    // ---------- active package for the vehicle ----------

    /// <summary>
    /// Loads the matching package for <paramref name="profile"/> and shows it, without touching the banner.
    /// Does nothing unless the package set (not the generic module) handles the vehicle. Never throws.
    /// </summary>
    private async Task LoadOemPackageSessionAsync(VehicleProfile profile, IDiagnosticAdapter? adapter)
    {
        try
        {
            if (ResolveOemModule(profile) is not PackageOemModuleSet set)
                return;

            if (adapter is not null)
                await set.LoadAsync(profile, adapter);

            ShowActiveOemPackage(profile);
        }
        catch (Exception ex)
        {
            AppendDiagnosticLog($"OEM package load failed: {ex.Message}");
            ClearActiveOemPackage();
        }

        await RefreshOnboardTestPageIfOpenAsync();
    }

    /// <summary>
    /// Surfaces the package that handles <paramref name="profile"/> (name, version, tier badge) and re-describes
    /// the DTCs already listed. Returns the label, or null when no package applies.
    /// </summary>
    private string? ShowActiveOemPackage(VehicleProfile profile)
    {
        if (ResolveOemModule(profile) is not PackageOemModuleSet set)
        {
            ClearActiveOemPackage();
            return null;
        }

        string? label;
        var session = set.ActiveSession;
        if (session is not null && ReferenceEquals(session.Profile, profile))
        {
            ActiveOemPackageSession = session;
            label = $"OEM package: {OemDtcText.SessionLabel(session)}";
        }
        else if (set.Select(profile) is { } matched)
        {
            // Matched by make/year/region, but nothing was loaded (no adapter yet, or the load failed).
            ActiveOemPackageSession = null;
            label = $"OEM package: {matched.Manifest.Name} v{matched.Version} ({OemTiers.Badge(matched.Tier)}) — not loaded yet";
        }
        else
        {
            ClearActiveOemPackage();
            return null;
        }

        ActiveOemPackageLabel = label;
        if (_lastDtcs.Count > 0)
            RebuildDtcRows();
        return label;
    }

    private void ClearActiveOemPackage()
    {
        ActiveOemPackageSession = null;
        if (ActiveOemPackageLabel.Length > 0)
            ActiveOemPackageLabel = "";
    }

    // ---------- Settings › OEM packages ----------

    /// <summary>Install package…: pick a .gseoem file, then install it.</summary>
    [RelayCommand]
    public async Task InstallOemPackageAsync()
    {
        string? path;
        try
        {
            path = PickOemPackageFileAsync is null ? null : await PickOemPackageFileAsync();
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Could not open the file picker: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
            return;

        await InstallOemPackageFromPathAsync(path);
    }

    /// <summary>
    /// Installs the package at <paramref name="path"/>. A package that fails validation is not installed and the
    /// package in use is untouched; each validation error is listed in <see cref="OemPackageErrors"/>.
    /// </summary>
    public async Task InstallOemPackageFromPathAsync(string path)
    {
        OemPackageErrors.Clear();
        if (_oemPackages?.Store is not { } store)
        {
            OemPackagesStatusMessage = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        OemPackagesStatusMessage = "Installing package…";
        try
        {
            var info = await store.InstallAsync(path);
            RefreshInstalledOemPackages();
            OemPackagesStatusMessage = $"Installed {info.Name} v{info.Version} ({OemTiers.Badge(info.Tier)}).";
        }
        catch (OemPackageException ex)
        {
            ShowOemInstallErrors(ex);
        }
        catch (OperationCanceledException)
        {
            OemPackagesStatusMessage = "Install cancelled.";
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Package not installed: {ex.Message} The package in use was not changed.";
            AppendDiagnosticLog($"OEM package install failed: {ex.Message}");
        }
    }

    private void ShowOemInstallErrors(OemPackageException ex, string headline = "Package not installed. The package in use was not changed.")
    {
        OemPackagesStatusMessage = headline;
        var errors = ex.Errors.Count > 0 ? ex.Errors : new[] { ex.Message };
        foreach (var error in errors.Take(MaxShownOemPackageErrors))
            OemPackageErrors.Add(error);
        if (errors.Count > MaxShownOemPackageErrors)
            OemPackageErrors.Add($"…and {errors.Count - MaxShownOemPackageErrors} more.");
        AppendDiagnosticLog($"OEM package rejected: {ex.Message}");
    }

    /// <summary>Remove (soft): the package stops being used; its files stay so Roll back can restore it.</summary>
    public async Task RemoveOemPackageAsync(OemPackageRowViewModel? row)
    {
        if (row is null || !row.CanRemove)
            return;

        if (ConfirmRemoveOemPackageAsync is { } confirm && !await confirm(row))
            return;

        await RunOemStoreActionAsync(
            store => store.RemoveAsync(row.Id),
            $"Removed {row.Title}. Roll back restores it.");
    }

    /// <summary>Roll back: re-activate the previous (or just-removed) version.</summary>
    public async Task RollbackOemPackageAsync(OemPackageRowViewModel? row)
    {
        if (row is null || !row.CanRollback)
            return;

        await RunOemStoreActionAsync(
            store => store.RollbackAsync(row.Id),
            $"Rolled back {row.Name}.");
    }

    /// <summary>Reload: re-read the package folder (for example after files were copied in by IT).</summary>
    [RelayCommand]
    public async Task ReloadOemPackagesAsync()
    {
        if (_oemPackages?.Store is not { } store)
        {
            OemPackagesStatusMessage = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        OemPackageErrors.Clear();
        try
        {
            await store.ReloadAsync();
            RefreshInstalledOemPackages();
            OemPackagesStatusMessage = $"Reloaded: {InstalledOemPackages.Count(r => r.IsActive)} package(s) active.";
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Reload failed: {ex.Message}";
            AppendDiagnosticLog($"OEM package reload failed: {ex.Message}");
        }
    }

    private async Task RunOemStoreActionAsync(Func<OemPackageStore, Task> action, string successMessage)
    {
        OemPackageErrors.Clear();
        if (_oemPackages?.Store is not { } store)
        {
            OemPackagesStatusMessage = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        try
        {
            await action(store);
            RefreshInstalledOemPackages();
            OemPackagesStatusMessage = successMessage;
        }
        catch (OemPackageException ex)
        {
            ShowOemInstallErrors(ex, "That did not work. The package in use was not changed.");
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"That did not work: {ex.Message}";
            AppendDiagnosticLog($"OEM package action failed: {ex.Message}");
        }
    }
}
