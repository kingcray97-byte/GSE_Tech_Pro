using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// OBD II "Onboard Test" page: SAE J1979 service $08 (request control of on-board system, test or
/// component). Shown only in the OBD II tool. The technician reads which tests the vehicle offers
/// (TID $00) and can start the EVAP system leak test (TID $01) after a safety confirmation.
/// Results are what the vehicle answered; nothing is assumed when it does not answer.
/// </summary>
public sealed partial class MainShellViewModel
{
    public const string OnboardTestSectionKey = "OnboardTest";

    // Static, so the same instance is returned every time (list selection compares by reference).
    private static readonly IReadOnlyList<SidebarItem> Obd2ModeSidebarItems = new[]
    {
        new SidebarItem(OnboardTestSectionKey, "Onboard Test", "", "Diagnostics"),
    };

    /// <summary>Safety notice shown on the page and in the confirmation dialog (AGENTS.md rule 6).</summary>
    public const string EvapLeakTestSafetyText =
        "Fuel vapour hazard: no smoking, sparks or open flame near the vehicle. Vehicle parked, " +
        "wheels chocked, transmission in Park/Neutral. Follow the manufacturer's EVAP leak test " +
        "procedure for the required conditions, the test equipment to use and how to end the test. " +
        "The ECU decides when the EVAP system is sealed and when it is released.";

    /// <summary>Instance accessor for <see cref="EvapLeakTestSafetyText"/> (x:Bind cannot reach a const through ViewModel).</summary>
    public string EvapLeakTestSafetyNotice => EvapLeakTestSafetyText;

    [ObservableProperty]
    private string _onBoardTestSupportText = "Not read. Press \"Read Supported Tests\" to ask the vehicle (service $08, TID $00).";

    [ObservableProperty]
    private string _onBoardTestResultText = "No test run yet.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnBoardTestIdle))]
    private bool _isOnBoardTestBusy;

    public bool OnBoardTestIdle => !IsOnBoardTestBusy;

    public Visibility OnboardTestSectionVisibility =>
        ActiveSectionKey == OnboardTestSectionKey ? Visibility.Visible : Visibility.Collapsed;

    [RelayCommand]
    public async Task ReadOnBoardTestSupportAsync()
    {
        var adapter = _activeAdapter;
        if (adapter is null || !adapter.IsConnected)
        {
            OnBoardTestSupportText = "Connect to the vehicle first.";
            return;
        }

        IsOnBoardTestBusy = true;
        try
        {
            var report = await adapter.ReadOnBoardTestSupportAsync();
            OnBoardTestSupportText = OnBoardTestSupportSummary(report);
        }
        catch (Exception ex)
        {
            OnBoardTestSupportText = $"Not read: {ex.Message}";
            AppendDiagnosticLog($"On-board test support read failed: {ex.Message}");
        }
        finally
        {
            IsOnBoardTestBusy = false;
        }
    }

    [RelayCommand]
    public async Task RunEvapLeakTestAsync()
    {
        var adapter = _activeAdapter;
        if (adapter is null || !adapter.IsConnected)
        {
            OnBoardTestResultText = "Connect to the vehicle first.";
            return;
        }

        if (SelectedProtocol != ProtocolType.OBD2)
        {
            OnBoardTestResultText = "The EVAP leak test is an OBD II service ($08). Select OBD II first.";
            return;
        }

        if (DialogXamlRoot is null)
        {
            OnBoardTestResultText = "Cannot show the confirmation dialog; the test was not started.";
            return;
        }

        if (!await ConfirmEvapLeakTestAsync())
        {
            OnBoardTestResultText = "EVAP leak test cancelled. Nothing was sent to the vehicle.";
            return;
        }

        AppendDiagnosticLog(
            $"EVAP leak test (service $08 TID $01) requested — Technician: {SelectedTechnician} | Adapter: {AdapterDeviceName}");

        IsOnBoardTestBusy = true;
        try
        {
            // Confirmed is set only here, after the technician pressed "Start Test" above.
            var result = await adapter.RunOnBoardTestAsync(new OnBoardTestParams
            {
                TestId = ObdOnBoardTestIds.EvapLeakTest,
                Confirmed = true,
                Technician = SelectedTechnician,
            });
            OnBoardTestResultText = OnBoardTestOutcomeText(result);
            AppendDiagnosticLog($"EVAP leak test: {OnBoardTestResultText}");
            StatusBannerMessage = result.Accepted
                ? "EVAP leak test accepted by the vehicle."
                : "EVAP leak test NOT started by the vehicle.";
        }
        catch (Exception ex)
        {
            OnBoardTestResultText = $"EVAP leak test not started: {ex.Message}";
            AppendDiagnosticLog(OnBoardTestResultText);
            StatusBannerMessage = OnBoardTestResultText;
        }
        finally
        {
            IsOnBoardTestBusy = false;
        }
    }

    /// <summary>Text for the "Supported tests" line: per ECU, or why there is nothing to show.</summary>
    public static string OnBoardTestSupportSummary(OnBoardTestSupportReport? report)
    {
        if (report is null)
            return "Not available: on-board tests (service $08) are OBD II only.";

        var prefix = report.IsSimulated ? "SIMULATED — " : "";
        if (report.Ecus.Count == 0)
            return prefix + "No ECU answered service $08 TID $00. This vehicle does not offer on-board tests.";

        var lines = report.Ecus.Select(e => e.TestIds.Count == 0
            ? $"{e.Ecu}: no tests supported"
            : $"{e.Ecu}: {string.Join(", ", e.TestIds.Select(t => $"${t:X2} {ObdOnBoardTestIds.Name(t)}"))}");
        return prefix + string.Join(Environment.NewLine, lines);
    }

    /// <summary>Text after a test request: what each ECU answered, never "started" without a 48 reply.</summary>
    public static string OnBoardTestOutcomeText(OnBoardTestResult result)
    {
        var prefix = result.IsSimulated ? "SIMULATED — " : "";
        if (result.Replies.Count == 0)
            return prefix + $"No ECU answered the {ObdOnBoardTestIds.Name(result.TestId)} request (service $08). The test was not started.";

        var detail = string.Join(" ", result.Replies.Select(r => $"{r.Ecu}: {r.Detail}"));
        return result.Accepted
            ? prefix + $"{detail} Continue with the manufacturer's leak test procedure."
            : prefix + $"Test not started. {detail}";
    }

    private async Task<bool> ConfirmEvapLeakTestAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "Start EVAP System Leak Test (Mode $08, TID $01)",
            Content = "This asks the vehicle's ECU to seal the evaporative emission (EVAP) system so an " +
                      "off-board leak test (for example a smoke or pressure test) can be run.\n\n" +
                      EvapLeakTestSafetyText + "\n\n" +
                      "Do you want to send the EVAP leak test request?",
            PrimaryButtonText = "Start Test",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = DialogXamlRoot,
        };
        MainWindow.UseTouchButtons(dialog);

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
