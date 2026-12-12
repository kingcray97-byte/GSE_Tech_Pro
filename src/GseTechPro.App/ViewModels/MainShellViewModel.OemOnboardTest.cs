using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.Oem;
using Microsoft.UI.Xaml;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// Heavy Duty and VCI (OEM) "Onboard Test" page: special OEM tests. The page reads which modules answer on the
/// bus (ABS, body, door …) and shows each as a button; selecting one lists the actuator tests and reset /
/// relearn functions the installed OEM packages describe for it (see <see cref="OemOnboardTestCatalog"/>).
/// Start and Stop are in MainShellViewModel.OemOnboardTestRun.cs (simulator) and OemRealReset.cs (module resets on
/// a real vehicle, ADR-017); otherwise the page sends nothing beyond the module list request. The OBD II page (service $08) is separate,
/// in MainShellViewModel.OnboardTest.cs.
/// </summary>
public sealed partial class MainShellViewModel
{
    public const string OemOnboardTestSectionKey = "OemOnboardTest";

    /// <summary>Safety notice at the top of the page (AGENTS.md rule 6).</summary>
    public const string OemOnboardTestSafetyText =
        "Special tests move actuators, cycle valves and change module state. Before any test: follow the " +
        "manufacturer's procedure, apply lockout/tagout, release stored hydraulic and air pressure, keep clear of " +
        "moving parts and high-voltage circuits, and never run a test with the equipment near an aircraft. " +
        "Tests come from the installed OEM packages. On a real vehicle only module resets can run, and only after " +
        "an administrator allows them for the package; every other test runs on the simulator only.";

    /// <summary>Instance accessor for <see cref="OemOnboardTestSafetyText"/> (x:Bind cannot reach a const through ViewModel).</summary>
    public string OemOnboardTestSafetyNotice => OemOnboardTestSafetyText;

    public const string OemOnboardNotReadText = "Modules not read yet. Press \"Detect Modules\".";

    /// <summary>Detected modules, one button each.</summary>
    public ObservableCollection<OnboardModuleButton> OnboardModules { get; } = new();

    /// <summary>Tests of <see cref="SelectedOnboardModule"/>.</summary>
    public ObservableCollection<OnboardTestRow> OnboardModuleTests { get; } = new();

    [ObservableProperty]
    private string _oemOnboardStatusText = OemOnboardNotReadText;

    [ObservableProperty]
    private string _oemOnboardTestsHeader = "Select a module to see its tests.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemOnboardIdle))]
    private bool _isOemOnboardBusy;

    public bool OemOnboardIdle => !IsOemOnboardBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnboardNoTestsVisibility))]
    [NotifyPropertyChangedFor(nameof(OnboardTestFilterVisibility))]
    private OnboardModuleButton? _selectedOnboardModule;

    /// <summary>
    /// Most test cards drawn at once. Each card is large, and an engine module can have hundreds of tests;
    /// drawing them all makes the page slow on the tablet and typing in the search box lag.
    /// </summary>
    public const int MaxShownOnboardTests = 50;

    /// <summary>"Showing the first 50 of 136 …" under the list when it is cut short; empty otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnboardTestsMoreVisibility))]
    private string _onboardTestsMoreText = "";

    public Visibility OnboardTestsMoreVisibility =>
        string.IsNullOrEmpty(OnboardTestsMoreText) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Search text for the selected module's tests; every word must appear in the name, type or description.</summary>
    [ObservableProperty]
    private string _onboardTestFilterText = "";

    public Visibility OemOnboardTestSectionVisibility =>
        ActiveSectionKey == OemOnboardTestSectionKey ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>"No tests" note under a selected module that has none.</summary>
    public Visibility OnboardNoTestsVisibility =>
        SelectedOnboardModule is { Tests.Count: 0 } ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The search box shows only when the selected module has tests to search.</summary>
    public Visibility OnboardTestFilterVisibility =>
        SelectedOnboardModule is { Tests.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    partial void OnSelectedOnboardModuleChanged(OnboardModuleButton? value) => ApplyOnboardTestFilter();

    partial void OnOnboardTestFilterTextChanged(string value) => ApplyOnboardTestFilter();

    [RelayCommand]
    private void ClearOnboardTestFilter() => OnboardTestFilterText = "";

    /// <summary>True when every word of <paramref name="filter"/> appears in the test's name, type or description.</summary>
    public static bool OnboardTestMatches(OnboardTestRow test, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        var words = filter.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.All(w =>
            test.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            test.KindText.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            test.Description.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyOnboardTestFilter()
    {
        var keep = SelectedOnboardTest;
        OnboardModuleTests.Clear();
        OnboardTestsMoreText = "";
        var module = SelectedOnboardModule;
        if (module is null)
        {
            SelectedOnboardTest = null;
            OemOnboardTestsHeader = "Select a module to see its tests.";
            return;
        }

        var filter = OnboardTestFilterText?.Trim() ?? "";
        var shown = 0;
        foreach (var test in module.Tests.Where(t => OnboardTestMatches(t, filter)))
        {
            if (shown < MaxShownOnboardTests)
                OnboardModuleTests.Add(test);
            shown++;
        }

        SelectedOnboardTest = keep is not null && OnboardModuleTests.Contains(keep) ? keep : null;

        if (shown > MaxShownOnboardTests)
            OnboardTestsMoreText =
                $"Showing the first {MaxShownOnboardTests} of {shown} tests. Type in the search box to find the one you need.";

        OemOnboardTestsHeader = filter.Length == 0 || module.Tests.Count == 0
            ? $"{module.Label} — {module.TestCountText}"
            : $"{module.Label} — {shown} of {module.TestCountText} match \"{filter}\"";
    }

    /// <summary>Asks the adapter which modules answer and rebuilds the module buttons. Never throws.</summary>
    [RelayCommand]
    public async Task DetectOnboardModulesAsync()
    {
        var adapter = _activeAdapter;
        if (adapter is null || !IsConnected)
        {
            ClearOnboardModules();
            OemOnboardStatusText = "Connect to the vehicle first. Modules are read from the vehicle; none are assumed.";
            return;
        }

        IsOemOnboardBusy = true;
        try
        {
            var info = await adapter.GetVehicleInfoAsync();
            var sessions = OnboardPackageSessions();
            var modules = OemOnboardTestCatalog.Build(info.Ecus, sessions);

            var previous = SelectedOnboardModule?.Id;
            ClearOnboardModules();
            foreach (var module in modules)
                OnboardModules.Add(module);

            var prefix = adapter.IsSimulated ? "SIMULATED — " : "";
            var testCount = modules.Sum(m => m.Tests.Count);
            OemOnboardStatusText = modules.Count == 0
                ? prefix + "No module answered. Check the connection and the protocol, then try again."
                : sessions.Count == 0
                    ? prefix + $"{Plural(modules.Count, "module")} detected. No OEM package is loaded for this vehicle, so no special tests are listed. Select the vehicle (make/model) to load its package."
                    : prefix + $"{Plural(modules.Count, "module")} detected, {Plural(testCount, "test")} in {string.Join(", ", sessions.Select(s => s.PackageName))}.";

            SelectedOnboardModule = OnboardModules.FirstOrDefault(m => m.Id == previous)
                ?? OnboardModules.FirstOrDefault(m => m.Tests.Count > 0);
        }
        catch (Exception ex)
        {
            ClearOnboardModules();
            OemOnboardStatusText = $"Modules not read: {ex.Message}";
            AppendDiagnosticLog($"Onboard Test module read failed: {ex.Message}");
        }
        finally
        {
            IsOemOnboardBusy = false;
        }
    }

    /// <summary>The page lists tests from the vehicle's OEM package: re-read it when the vehicle changes while it is open.</summary>
    private async Task RefreshOnboardTestPageIfOpenAsync()
    {
        if (ActiveSectionKey == OemOnboardTestSectionKey && IsConnected)
            await DetectOnboardModulesAsync();
    }

    /// <summary>The active package session and the other packages that match the vehicle.</summary>
    private List<OemPackageSession> OnboardPackageSessions()
    {
        var list = new List<OemPackageSession>();
        if (ActiveOemPackageSession is { } session)
        {
            list.Add(session);
            list.AddRange(session.Companions);
        }

        return list;
    }

    private void ClearOnboardModules()
    {
        SelectedOnboardModule = null;
        OnboardModules.Clear();
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}
