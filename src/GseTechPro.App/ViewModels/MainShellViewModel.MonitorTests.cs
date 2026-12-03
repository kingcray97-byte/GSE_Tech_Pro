using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// "OBD Monitors" page (Shop Foreman Pro screen 08): OBD-II service $06 on-board monitor test
/// results, one row per test with the ECU's own limits. Readiness (screen 09) stays on its own page.
/// </summary>
public sealed partial class MainShellViewModel
{
    public const string NotReadMonitorTestsText = "Not read. Press \"Read Monitor Tests\" to ask the vehicle (service $06).";

    public ObservableCollection<MonitorTestRowViewModel> MonitorTests { get; } = new();

    [ObservableProperty]
    private string _monitorTestsStatusText = NotReadMonitorTestsText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonitorTestsIdle))]
    private bool _isReadingMonitorTests;

    public bool MonitorTestsIdle => !IsReadingMonitorTests;

    public Visibility MonitorTestsSectionVisibility =>
        ActiveSectionKey == "Monitors" ? Visibility.Visible : Visibility.Collapsed;

    [RelayCommand]
    public async Task ReadMonitorTestsAsync()
    {
        var adapter = _activeAdapter;
        if (adapter is null || !adapter.IsConnected)
        {
            MonitorTestsStatusText = "Connect to the vehicle first.";
            return;
        }

        if (SelectedProtocol != ProtocolType.OBD2)
        {
            MonitorTests.Clear();
            MonitorTestsStatusText = "On-board monitor tests (service $06) are OBD II only.";
            return;
        }

        IsReadingMonitorTests = true;
        MonitorTestsStatusText = "Reading monitor test results…";
        try
        {
            var report = await adapter.ReadMonitorTestsAsync();
            MonitorTests.Clear();
            foreach (var result in report?.Results ?? Array.Empty<MonitorTestResult>())
                MonitorTests.Add(new MonitorTestRowViewModel(result, report!.IsSimulated, IsDarkTheme, IsSunlightMode));
            MonitorTestsStatusText = MonitorTestsSummary(report);
        }
        catch (Exception ex)
        {
            MonitorTestsStatusText = $"Not read: {ex.Message}";
            AppendDiagnosticLog($"Monitor test read (service $06) failed: {ex.Message}");
        }
        finally
        {
            IsReadingMonitorTests = false;
        }
    }

    /// <summary>One line above the table: what was read, or why nothing is shown.</summary>
    public static string MonitorTestsSummary(MonitorTestReport? report)
    {
        if (report is null)
            return "Not available: on-board monitor tests (service $06) are OBD II only.";

        var prefix = report.IsSimulated ? "SIMULATED — " : "";
        if (report.Results.Count == 0)
            return prefix + "The vehicle reported no monitor test results (service $06).";

        var failed = report.Results.Count(r => !r.Passed);
        var format = report.IsCan
            ? ""
            : " Non-CAN results are raw values: their units and scaling come from the manufacturer.";
        return prefix + $"{report.Results.Count} test result(s), {failed} outside the ECU's limits.{format}";
    }

    /// <summary>Formats a monitor value: scaled values to four decimals, raw values as whole numbers.</summary>
    public static string FormatMonitorValue(double? value, bool isScaled) =>
        value is null ? "" : isScaled ? value.Value.ToString("0.####", CultureInfo.CurrentCulture) : value.Value.ToString("0", CultureInfo.CurrentCulture);
}

/// <summary>One row of the OBD Monitors table (green = within the ECU's limits, red = outside).</summary>
public sealed class MonitorTestRowViewModel
{
    private readonly bool _isDarkTheme;
    private readonly bool _isSunlightMode;
    private SolidColorBrush? _resultBrush;

    public MonitorTestRowViewModel(MonitorTestResult result, bool isSimulated, bool isDarkTheme, bool isSunlightMode)
    {
        _isDarkTheme = isDarkTheme;
        _isSunlightMode = isSunlightMode;
        Ecu = result.Ecu;
        Monitor = result.MonitorId is { } mid ? $"${mid:X2} {result.MonitorName}" : result.MonitorName;
        TestId = result.ComponentId is { } cid ? $"${result.TestId:X2} / CID ${cid:X2}" : $"${result.TestId:X2}";
        TestName = result.TestName;
        Min = MainShellViewModel.FormatMonitorValue(result.Min, result.IsScaled);
        Max = MainShellViewModel.FormatMonitorValue(result.Max, result.IsScaled);
        Actual = MainShellViewModel.FormatMonitorValue(result.Value, result.IsScaled);
        Unit = result.IsScaled ? result.Unit : "raw";
        Passed = result.Passed;
        ResultText = (result.Passed ? "Pass" : "FAIL") + (isSimulated ? " (SIM)" : "");
    }

    public string Ecu { get; }
    public string Monitor { get; }
    public string TestId { get; }
    public string TestName { get; }
    public string Min { get; }
    public string Max { get; }
    public string Actual { get; }
    public string Unit { get; }
    public bool Passed { get; }
    public string ResultText { get; }

    /// <summary>Created on first use (on the UI thread by x:Bind), so rows can be built off it in tests.</summary>
    public SolidColorBrush ResultBrush => _resultBrush ??= new SolidColorBrush((Passed, _isSunlightMode, _isDarkTheme) switch
    {
        (true, true, _) => Color.FromArgb(0xFF, 0x00, 0x71, 0x00),
        (true, false, true) => Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F),
        (true, false, false) => Color.FromArgb(0xFF, 0x0F, 0x7B, 0x0F),
        (false, true, _) => Color.FromArgb(0xFF, 0xA8, 0x00, 0x00),
        (false, false, true) => Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4),
        (false, false, false) => Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C),
    });
}
