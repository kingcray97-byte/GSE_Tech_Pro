using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.Core.Contracts;
using GseTechPro.Oem;
using Microsoft.UI.Xaml;

namespace GseTechPro.App.ViewModels;

// Setup › OEM Packages: the package-manager page (ADR-015, Phase 11). Lists installed and removed packages, shows
// what each one holds (tier, coverage note, match rules, counts), searches its codes, and installs files only after
// a check that says what installing would do. Packages are data only: nothing on this page talks to a vehicle.
public sealed partial class MainShellViewModel
{
    /// <summary>Page key of the package manager.</summary>
    public const string OemPackageManagerSectionKey = "OemPackages";

    /// <summary>How many files one install check reads (a folder with more lists the first ones and says so).</summary>
    public const int MaxCheckedOemPackageFiles = 50;

    private CancellationTokenSource? _oemDetailsCts;

    public bool IsOemPackageManagerVisible => ActiveSectionKey == OemPackageManagerSectionKey;

    public Visibility OemPackageManagerVisibility => IsOemPackageManagerVisible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Rows of the package list after the filter box.</summary>
    public ObservableCollection<OemPackageRowViewModel> FilteredOemPackages { get; } = new();

    /// <summary>Filter for the package list (name, id, tier, status).</summary>
    [ObservableProperty]
    private string _oemPackageFilterText = "";

    partial void OnOemPackageFilterTextChanged(string value) => ApplyOemPackageFilter();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemPackageDetailsVisibility))]
    [NotifyPropertyChangedFor(nameof(OemPackageNoSelectionVisibility))]
    private OemPackageRowViewModel? _selectedOemPackage;

    partial void OnSelectedOemPackageChanged(OemPackageRowViewModel? value)
    {
        _oemRunnableResets = 0; // known once the package is read
        RefreshOemResetPolicy();
        _ = LoadOemPackageDetailsAsync(value);
    }

    /// <summary>Details of the selected package, or null while loading / when nothing is selected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemPackageDetailsContentVisibility))]
    private OemPackageDetailsViewModel? _oemPackageDetails;

    /// <summary>"Reading the package…", or why the details could not be read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemPackageDetailsStatusVisibility))]
    private string _oemPackageDetailsStatus = "";

    public Visibility OemPackageDetailsVisibility => SelectedOemPackage is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility OemPackageNoSelectionVisibility => SelectedOemPackage is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OemPackageDetailsContentVisibility => OemPackageDetails is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility OemPackageDetailsStatusVisibility =>
        string.IsNullOrWhiteSpace(OemPackageDetailsStatus) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>"3 active, 1 removed" for the Settings card and the page header.</summary>
    public string OemPackagesSummaryText
    {
        get
        {
            if (_oemPackages?.Store is null)
                return _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            var active = InstalledOemPackages.Count(r => r.IsActive);
            var removed = InstalledOemPackages.Count - active;
            if (active == 0 && removed == 0)
                return "No OEM packages installed.";
            return removed == 0
                ? $"{active} package{(active == 1 ? "" : "s")} active."
                : $"{active} package{(active == 1 ? "" : "s")} active, {removed} removed (can be rolled back).";
        }
    }

    // ---------- install check ----------

    /// <summary>Files checked for install, with what installing each would do.</summary>
    public ObservableCollection<OemInstallCandidateViewModel> OemInstallCandidates { get; } = new();

    public Visibility OemInstallCheckVisibility => OemInstallCandidates.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>"Allow older versions": lets a checked file replace a newer active version.</summary>
    [ObservableProperty]
    private bool _allowOemDowngrade;

    partial void OnAllowOemDowngradeChanged(bool value)
    {
        foreach (var candidate in OemInstallCandidates)
            candidate.SetAllowDowngrade(value);
        NotifyOemInstallCheckChanged();
    }

    public Visibility OemDowngradeOptionVisibility =>
        OemInstallCandidates.Any(c => c.IsDowngrade) ? Visibility.Visible : Visibility.Collapsed;

    public int OemInstallSelectedCount => OemInstallCandidates.Count(c => c.WillInstall);

    public bool CanInstallCheckedOemPackages => !IsOemInstallBusy && OemInstallSelectedCount > 0;

    public string InstallCheckedOemPackagesText => OemInstallSelectedCount switch
    {
        0 => "Install",
        1 => "Install 1 package",
        var n => $"Install {n} packages",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallCheckedOemPackages))]
    [NotifyPropertyChangedFor(nameof(CanCheckOemPackages))]
    private bool _isOemInstallBusy;

    public bool CanCheckOemPackages => !IsOemInstallBusy;

    /// <summary>Set by MainWindow: file picker for one or more .gseoem files (null or empty = cancelled).</summary>
    public Func<Task<IReadOnlyList<string>?>>? PickOemPackageFilesAsync { get; set; }

    /// <summary>Set by MainWindow: folder picker (for example a USB drive from the shop office).</summary>
    public Func<Task<string?>>? PickOemPackageFolderAsync { get; set; }

    /// <summary>Set by MainWindow: confirm before a package stops being used. Null = no dialog (tests).</summary>
    public Func<OemPackageRowViewModel, Task<bool>>? ConfirmRemoveOemPackageAsync { get; set; }

    // ---------- code search ----------

    public ObservableCollection<OemCodeHitViewModel> OemCodeHits { get; } = new();

    [ObservableProperty]
    private string _oemCodeSearchText = "";

    /// <summary>False = trouble codes, true = parameters (PIDs).</summary>
    [ObservableProperty]
    private bool _oemCodeSearchParameters;

    partial void OnOemCodeSearchParametersChanged(bool value)
    {
        if (OemCodeSearchText.Trim().Length > 0)
            SearchOemCodes();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemCodeSearchStatusVisibility))]
    private string _oemCodeSearchStatus = "";

    public Visibility OemCodeSearchStatusVisibility =>
        string.IsNullOrWhiteSpace(OemCodeSearchStatus) ? Visibility.Collapsed : Visibility.Visible;

    // ---------- navigation ----------

    /// <summary>Opens Setup › OEM Packages and selects the first package when none is selected.</summary>
    private void OpenOemPackageManager()
    {
        ActiveTool = "OEM Packages";
        ActiveSectionKey = OemPackageManagerSectionKey;
        BreadcrumbCategory = "Settings";
        BreadcrumbLeaf = "OEM Packages";
        RefreshInstalledOemPackages();
        if (SelectedOemPackage is null && FilteredOemPackages.Count > 0)
            SelectedOemPackage = FilteredOemPackages[0];
    }

    private void InitializeOemPackageManager()
    {
        OemInstallCandidates.CollectionChanged += (_, _) => NotifyOemInstallCheckChanged();
    }

    private void NotifyOemInstallCheckChanged()
    {
        OnPropertyChanged(nameof(OemInstallCheckVisibility));
        OnPropertyChanged(nameof(OemDowngradeOptionVisibility));
        OnPropertyChanged(nameof(OemInstallSelectedCount));
        OnPropertyChanged(nameof(CanInstallCheckedOemPackages));
        OnPropertyChanged(nameof(InstallCheckedOemPackagesText));
    }

    /// <summary>Called after the store's list is re-read: re-filters and keeps the same package selected.</summary>
    private void RefreshOemPackageManagerList()
    {
        OnPropertyChanged(nameof(OemPackagesSummaryText));
        ApplyOemPackageFilter();
    }

    private void ApplyOemPackageFilter()
    {
        var keepId = SelectedOemPackage?.Id;
        var words = OemPackageFilterText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var rows = InstalledOemPackages
            .Where(r => words.All(w =>
                r.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                r.Id.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                r.TierBadge.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                r.StatusText.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        FilteredOemPackages.Clear();
        foreach (var row in rows)
            FilteredOemPackages.Add(row);

        // Rows are rebuilt on every refresh, so re-select by id (the details reload: status may have changed).
        var reselect = keepId is null ? null : rows.FirstOrDefault(r => r.Id == keepId);
        if (!ReferenceEquals(SelectedOemPackage, reselect))
            SelectedOemPackage = reselect;
    }

    // ---------- details ----------

    /// <summary>Reads the selected package off the UI thread (re-checking its hashes) and shows what it holds.</summary>
    public async Task LoadOemPackageDetailsAsync(OemPackageRowViewModel? row)
    {
        _oemDetailsCts?.Cancel();
        _oemDetailsCts?.Dispose();
        _oemDetailsCts = null;
        OemPackageDetails = null;
        OemCodeHits.Clear();
        OemCodeSearchStatus = "";

        if (row is null)
        {
            OemPackageDetailsStatus = "";
            return;
        }

        if (_oemPackages?.Store is not { } store)
        {
            OemPackageDetailsStatus = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        var cts = new CancellationTokenSource();
        _oemDetailsCts = cts;
        OemPackageDetailsStatus = "Reading the package…";
        try
        {
            var info = row.Info;
            var package = await Task.Run(() => store.Loader.Open(info.InstallPath), cts.Token);
            if (cts.IsCancellationRequested)
                return;
            OemPackageDetails = OemPackageDetailsViewModel.Build(info, package);
            OemPackageDetailsStatus = "";
            _oemRunnableResets = CountRunnableResets(package);
            RefreshOemResetPolicy();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested)
                return;
            OemPackageDetailsStatus = ex is OemPackageException oem && oem.Errors.Count > 0
                ? $"This package's files did not pass their checks: {oem.Errors[0]}"
                : $"Could not read this package: {ex.Message}";
            AppendDiagnosticLog($"OEM package details failed for {row.Id}: {ex.Message}");
        }
    }

    /// <summary>Remove (soft) from the package manager: asks first, then the package stops being used.</summary>
    [RelayCommand]
    public async Task RemoveSelectedOemPackageAsync()
    {
        if (SelectedOemPackage is { CanRemove: true } row)
            await RemoveOemPackageAsync(row);
    }

    /// <summary>Roll back from the package manager.</summary>
    [RelayCommand]
    public async Task RollbackSelectedOemPackageAsync()
    {
        if (SelectedOemPackage is { CanRollback: true } row)
            await RollbackOemPackageAsync(row);
    }

    // ---------- code search ----------

    /// <summary>Searches the selected package's trouble codes or parameters (works for removed packages too).</summary>
    [RelayCommand]
    public void SearchOemCodes()
    {
        OemCodeHits.Clear();
        if (OemPackageDetails is not { } details)
        {
            OemCodeSearchStatus = "Pick a package first.";
            return;
        }

        var query = OemCodeSearchText.Trim();
        if (query.Length == 0)
        {
            OemCodeSearchStatus = OemCodeSearchParameters
                ? "Type a parameter id or words from its name."
                : "Type a code (for example the display code) or words from its description.";
            return;
        }

        var hits = details.Search(query, OemCodeSearchParameters, out var total);
        foreach (var hit in hits)
            OemCodeHits.Add(hit);

        var kind = OemCodeSearchParameters ? "parameter" : "trouble code";
        OemCodeSearchStatus = total switch
        {
            0 => $"No {kind} in {details.Name} matches \"{query}\".",
            _ when total > hits.Count => $"{total:N0} matches; showing the first {hits.Count}. Add words to narrow it down.",
            1 => $"1 {kind} matches.",
            _ => $"{total:N0} {kind}s match.",
        };
    }

    // ---------- install check and install ----------

    /// <summary>Install from file…: pick one or more .gseoem files, then check them (nothing is installed yet).</summary>
    [RelayCommand]
    public async Task CheckOemPackageFilesAsync()
    {
        IReadOnlyList<string>? paths;
        try
        {
            paths = PickOemPackageFilesAsync is null ? null : await PickOemPackageFilesAsync();
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Could not open the file picker: {ex.Message}";
            return;
        }

        if (paths is null || paths.Count == 0)
            return;
        await CheckOemPackagePathsAsync(paths);
    }

    /// <summary>Install from folder…: every .gseoem file directly in a folder (a USB drive, a shared folder).</summary>
    [RelayCommand]
    public async Task CheckOemPackageFolderAsync()
    {
        string? folder;
        try
        {
            folder = PickOemPackageFolderAsync is null ? null : await PickOemPackageFolderAsync();
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Could not open the folder picker: {ex.Message}";
            return;
        }

        if (string.IsNullOrWhiteSpace(folder))
            return;
        await CheckOemPackageFolderPathAsync(folder);
    }

    /// <summary>Checks every .gseoem file directly inside <paramref name="folder"/> (not its subfolders).</summary>
    public async Task CheckOemPackageFolderPathAsync(string folder)
    {
        List<string> files;
        try
        {
            files = await Task.Run(() => Directory
                .EnumerateFiles(folder, "*.gseoem", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList());
        }
        catch (Exception ex)
        {
            OemPackageErrors.Clear();
            OemInstallCandidates.Clear();
            OemPackagesStatusMessage = $"Could not read the folder: {ex.Message}";
            return;
        }

        if (files.Count == 0)
        {
            OemPackageErrors.Clear();
            OemInstallCandidates.Clear();
            OemPackagesStatusMessage = $"No .gseoem package files in {folder}.";
            return;
        }

        await CheckOemPackagePathsAsync(files);
    }

    /// <summary>
    /// Validates each file off the UI thread (hashes, schema, engine range) and lists what installing it would do.
    /// Nothing is installed or changed here.
    /// </summary>
    public async Task CheckOemPackagePathsAsync(IReadOnlyList<string> paths)
    {
        OemPackageErrors.Clear();
        OemInstallCandidates.Clear();
        if (_oemPackages?.Store is not { } store)
        {
            OemPackagesStatusMessage = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        var limited = paths.Take(MaxCheckedOemPackageFiles).ToList();
        IsOemInstallBusy = true;
        OemPackagesStatusMessage = limited.Count == 1 ? "Checking the package…" : $"Checking {limited.Count} packages…";
        try
        {
            var reports = await Task.Run(() => limited
                .Select(p => (Path: p, Report: ValidateForCheck(store, p)))
                .ToList());
            var candidates = OemInstallPlanner.Plan(reports, store.List());
            foreach (var candidate in candidates)
            {
                candidate.SetAllowDowngrade(AllowOemDowngrade);
                candidate.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(OemInstallCandidateViewModel.WillInstall))
                        NotifyOemInstallCheckChanged();
                };
                OemInstallCandidates.Add(candidate);
            }

            var ready = candidates.Count(c => c.WillInstall);
            var bad = candidates.Count(c => c.Action == OemInstallAction.Invalid);
            var message = ready switch
            {
                0 => "Nothing to install.",
                1 => "1 package is ready to install.",
                _ => $"{ready} packages are ready to install.",
            };
            if (bad > 0)
                message += $" {bad} file{(bad == 1 ? "" : "s")} failed the checks and will not be installed.";
            if (paths.Count > limited.Count)
                message += $" Only the first {limited.Count} of {paths.Count} files were checked.";
            OemPackagesStatusMessage = message + (ready > 0 ? " Nothing is installed until you press Install." : "");
        }
        catch (Exception ex)
        {
            OemPackagesStatusMessage = $"Could not check the package files: {ex.Message}";
            AppendDiagnosticLog($"OEM package check failed: {ex.Message}");
        }
        finally
        {
            IsOemInstallBusy = false;
        }
    }

    private static OemValidationReport ValidateForCheck(OemPackageStore store, string path)
    {
        try
        {
            return store.Loader.ValidateDetailed(path);
        }
        catch (Exception ex)
        {
            return new OemValidationReport(
                new OemPackageValidationResult { IsValid = false, Errors = new[] { ex.Message } },
                Array.Empty<string>());
        }
    }

    /// <summary>Installs the ticked files one at a time; a file that fails leaves the package in use as it was.</summary>
    [RelayCommand]
    public async Task InstallCheckedOemPackagesAsync()
    {
        if (_oemPackages?.Store is not { } store)
        {
            OemPackagesStatusMessage = _oemPackages?.StartupError ?? "OEM packages are not available on this tablet.";
            return;
        }

        var toInstall = OemInstallCandidates.Where(c => c.WillInstall).ToList();
        if (toInstall.Count == 0 || IsOemInstallBusy)
            return;

        OemPackageErrors.Clear();
        IsOemInstallBusy = true;
        var installed = new List<string>();
        var failed = 0;
        try
        {
            foreach (var candidate in toInstall)
            {
                OemPackagesStatusMessage = $"Installing {candidate.Title}…";
                try
                {
                    var options = new OemInstallOptions { AllowDowngrade = candidate.IsDowngrade && AllowOemDowngrade };
                    var info = await store.InstallAsync(candidate.Path, options);
                    candidate.ResultText = $"Installed v{info.Version}.";
                    installed.Add(info.Id);
                }
                catch (OemPackageException ex)
                {
                    failed++;
                    candidate.ResultText = "Not installed: " + (ex.Errors.Count > 0 ? ex.Errors[0] : ex.Message);
                    AppendDiagnosticLog($"OEM package rejected: {ex.Message}");
                }
                catch (Exception ex)
                {
                    failed++;
                    candidate.ResultText = $"Not installed: {ex.Message}";
                    AppendDiagnosticLog($"OEM package install failed: {ex.Message}");
                }

                candidate.IsSelected = false;
            }
        }
        finally
        {
            IsOemInstallBusy = false;
        }

        RefreshInstalledOemPackages();
        if (installed.Count > 0 && FilteredOemPackages.FirstOrDefault(r => r.Id == installed[^1]) is { } last)
            SelectedOemPackage = last;

        OemPackagesStatusMessage = (installed.Count, failed) switch
        {
            (0, _) => "Nothing was installed. The packages in use were not changed.",
            (var n, 0) => n == 1 ? "Installed 1 package." : $"Installed {n} packages.",
            (var n, var f) => $"Installed {n}; {f} did not install (see each file). Those packages were not changed.",
        };
        NotifyOemInstallCheckChanged();
    }

    /// <summary>Closes the install check without installing anything.</summary>
    [RelayCommand]
    public void CancelOemInstallCheck()
    {
        OemInstallCandidates.Clear();
        OemPackagesStatusMessage = "";
    }
}
