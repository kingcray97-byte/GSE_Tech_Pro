using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.RawChannels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// Onboard Test page, Start / Stop for the selected OEM test on the <b>simulator</b>. On a real vehicle
/// everything goes through the 32-bit host instead (MainShellViewModel.OemRealTest.cs, ADR-017). A simulator start goes
/// through, in order: a request built only from
/// package data (<see cref="OemTestRequestPlanner"/>), the UDS safety gate (<see cref="UdsPolicy"/>: package
/// capability, app policy = simulator, safety warning, technician confirmation), a confirmation dialog with
/// the safety notice and the test's preconditions, then a <see cref="PolicyGatedRawChannel"/> on the simulator.
/// </summary>
public sealed partial class MainShellViewModel
{
    private const int OnboardTestTimeoutMs = 3000;

    /// <summary>The test highlighted in the list; Start / Stop act on it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OnboardTestRunPanelVisibility))]
    [NotifyPropertyChangedFor(nameof(CanStartOnboardTest))]
    private OnboardTestRow? _selectedOnboardTest;

    /// <summary>What Start would send, or why it cannot.</summary>
    [ObservableProperty]
    private string _onboardTestPlanText = "";

    /// <summary>What the module answered to the last start / stop.</summary>
    [ObservableProperty]
    private string _oemOnboardTestResultText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartOnboardTest))]
    [NotifyPropertyChangedFor(nameof(CanStopOnboardTest))]
    [NotifyPropertyChangedFor(nameof(OnboardTestRunPanelVisibility))]
    private bool _isOnboardTestRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartOnboardTest))]
    [NotifyPropertyChangedFor(nameof(CanStopOnboardTest))]
    private bool _isOnboardTestSending;

    /// <summary>
    /// Confirmation step; replaceable for tests (no XamlRoot there). Returns true only when the technician
    /// pressed Start in the dialog.
    /// </summary>
    public Func<OnboardTestRow, OemTestPlan, Task<bool>>? ConfirmOnboardTestAsync { get; set; }

    private OemTestPlan? _selectedOnboardTestPlan;
    private ActiveOnboardTest? _activeOnboardTest;

    /// <summary>Why the selected test cannot run on the connected real vehicle; null on the simulator or when it can.</summary>
    private string? _realTestProblem;

    /// <summary>Shown for a selected test, and while a test runs (so Stop stays reachable after a search or module change).</summary>
    public Visibility OnboardTestRunPanelVisibility =>
        SelectedOnboardTest is null && !IsOnboardTestRunning ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>"Running: Door lock actuator" while a test runs; empty otherwise.</summary>
    [ObservableProperty]
    private string _onboardTestRunningText = "";

    public bool CanStartOnboardTest =>
        _selectedOnboardTestPlan is { CanStart: true } && _realTestProblem is null && !IsOnboardTestRunning && !IsOnboardTestSending;

    public bool CanStopOnboardTest => IsOnboardTestRunning && !IsOnboardTestSending;

    partial void OnSelectedOnboardTestChanged(OnboardTestRow? value)
    {
        RefreshOnboardTestPlan();
        if (!IsOnboardTestRunning)
            OemOnboardTestResultText = "";
    }

    /// <summary>Works out what Start would do for the selected test on the current connection.</summary>
    private void RefreshOnboardTestPlan()
    {
        var row = SelectedOnboardTest;
        _selectedOnboardTestPlan = row is null ? null : OemTestRequestPlanner.Plan(row);
        _realTestProblem = row is not null && IsRealVehicleConnected ? RealTestProblem(row) : null;
        OnboardTestPlanText = _selectedOnboardTestPlan switch
        {
            null => "",
            { CanStart: false } plan => "Cannot start: " + plan.Reason,
            var plan when _realTestProblem is null => plan.Reason,
            _ => "Cannot start: " + _realTestProblem,
        };
        OnPropertyChanged(nameof(CanStartOnboardTest));
    }

    /// <summary>Starts the selected test. Never throws; the outcome is in <see cref="OemOnboardTestResultText"/>.</summary>
    [RelayCommand]
    public async Task StartOnboardTestAsync()
    {
        var row = SelectedOnboardTest;
        var plan = _selectedOnboardTestPlan;
        if (row is null || plan is null)
            return;
        if (!plan.CanStart)
        {
            OemOnboardTestResultText = "Cannot start: " + plan.Reason;
            return;
        }

        if (IsOnboardTestRunning)
        {
            OemOnboardTestResultText = "Stop the running test first.";
            return;
        }

        if (_activeAdapter is null || !IsConnected)
        {
            OemOnboardTestResultText = "Connect to the vehicle first.";
            return;
        }

        if (IsOnboardTestSending)
            return;

        if (_activeAdapter is not SimulatedDiagnosticAdapter simulator)
        {
            await StartRealTestAsync(row);
            return;
        }

        var gateRequest = new UdsPolicyRequest
        {
            ServiceId = plan.Start[0],
            PackageCapabilities = row.Package?.Capabilities ?? Array.Empty<string>(),
            RequiredCapability = plan.RequiredCapability,
            AppPolicyAllowsStateChanging = simulator.IsSimulated,
            HasSafetyWarning = row.SafetyWarningRefs.Count > 0 || row.Preconditions.Count > 0,
            UserConfirmed = true, // checked again below; refused here only for the other gates
        };
        var preCheck = UdsPolicy.Check(gateRequest);
        if (!preCheck.Allowed)
        {
            OemOnboardTestResultText = $"Refused by the safety gate: {preCheck.Reason} Nothing was sent.";
            return;
        }

        var confirm = ConfirmOnboardTestAsync ?? ShowOnboardTestConfirmationAsync;
        bool confirmed;
        try
        {
            confirmed = await confirm(row, plan);
        }
        catch (Exception ex)
        {
            OemOnboardTestResultText = $"Cannot show the confirmation dialog; the test was not started. ({ex.Message})";
            return;
        }

        if (!confirmed)
        {
            OemOnboardTestResultText = "Cancelled. Nothing was sent to the module.";
            return;
        }

        AppendDiagnosticLog(
            $"Onboard test '{row.Name}' started (SIMULATED) — Technician: {SelectedTechnician} | Module: {SelectedOnboardModule?.Id ?? "?"} | Request: {Convert.ToHexString(plan.Start)}");

        IsOnboardTestSending = true;
        IRawDiagnosticChannel? raw = null;
        DiagnosticChannelHandle? handle = null;
        var keepOpen = false;
        try
        {
            var ecu = row.PackageEcu;
            var addressing = new DiagnosticChannelAddressing
            {
                Protocol = ProtocolType.UDS,
                RequestId = ecu?.RequestId,
                ResponseId = ecu?.ResponseId,
                IsExtended = ecu?.IsExtended ?? false,
                TargetAddress = ecu?.TargetAddress,
                SourceAddress = ecu?.SourceAddress,
                EcuId = ecu?.Id,
            };
            raw = await ((IRawChannelSource)simulator).OpenRawChannelAsync(addressing);
            handle = await raw.OpenChannelAsync(addressing);
            simulator.SetAllowStateChanging(handle, true);
            var gated = new PolicyGatedRawChannel(raw, gateRequest with { UserConfirmed = true });

            if (plan.Session is { } session)
            {
                var sessionAnswer = await gated.SendRequestAsync(
                    handle, new[] { UdsServices.DiagnosticSessionControl, session }, OnboardTestTimeoutMs);
                if (sessionAnswer.IsNegative)
                {
                    OemOnboardTestResultText = "Not started: the module refused the diagnostic session. " + AnswerText(sessionAnswer);
                    AppendDiagnosticLog($"Onboard test '{row.Name}': {OemOnboardTestResultText}");
                    return;
                }
            }

            var answer = await gated.SendRequestAsync(handle, plan.Start, OnboardTestTimeoutMs);
            if (answer.IsNegative)
            {
                OemOnboardTestResultText = "Not started. " + AnswerText(answer);
            }
            else
            {
                OemOnboardTestResultText = "Started. " + AnswerText(answer) +
                    (plan.Stop is null ? "" : " Press Stop Test to end it.");
                if (plan.Stop is not null)
                {
                    _activeOnboardTest = new ActiveOnboardTest(row, plan, gated, raw, handle);
                    OnboardTestRunningText = $"Running: {row.Name}";
                    IsOnboardTestRunning = true;
                    keepOpen = true;
                }
            }

            AppendDiagnosticLog($"Onboard test '{row.Name}': {OemOnboardTestResultText}");
            StatusBannerMessage = $"Onboard test '{row.Name}': {(answer.IsNegative ? "not started" : "started")} (SIMULATED).";
        }
        catch (Exception ex)
        {
            OemOnboardTestResultText = $"Not started: {ex.Message}";
            AppendDiagnosticLog($"Onboard test '{row.Name}' failed: {ex.Message}");
        }
        finally
        {
            if (!keepOpen && raw is not null && handle is not null)
                await CloseQuietlyAsync(raw, handle);
            IsOnboardTestSending = false;
        }
    }

    /// <summary>Ends the running test (return control to module / stop routine). Never throws.</summary>
    [RelayCommand]
    public async Task StopOnboardTestAsync()
    {
        if (_activeRealTest is { } real)
        {
            await StopRealTestAsync(real);
            return;
        }

        var active = _activeOnboardTest;
        if (active is null)
            return;

        IsOnboardTestSending = true;
        try
        {
            var answer = await active.Channel.SendRequestAsync(active.Handle, active.Plan.Stop!, OnboardTestTimeoutMs);
            OemOnboardTestResultText = (answer.IsNegative ? "Stop refused. " : "Stopped. ") + AnswerText(answer);
        }
        catch (Exception ex)
        {
            OemOnboardTestResultText = $"Stop failed: {ex.Message}. Return the module to normal by the manufacturer's procedure.";
        }
        finally
        {
            AppendDiagnosticLog($"Onboard test '{active.Row.Name}': {OemOnboardTestResultText}");
            await CloseQuietlyAsync(active.Raw, active.Handle);
            _activeOnboardTest = null;
            OnboardTestRunningText = "";
            IsOnboardTestRunning = false;
            IsOnboardTestSending = false;
        }
    }

    /// <summary>
    /// The adapter went away. The simulator channel is gone with it; on a real vehicle the host sends the stop request
    /// before it lets go of the adapter.
    /// </summary>
    private void ForgetRunningOnboardTest()
    {
        if (_activeRealTest is { } real)
        {
            FinishRealTest(real, $"Disconnected while the test was running. The device program sends the stop request by itself. {CheckModuleText}");
            return;
        }

        if (_activeOnboardTest is not { } active)
            return;
        _activeOnboardTest = null;
        OnboardTestRunningText = "";
        IsOnboardTestRunning = false;
        OemOnboardTestResultText = $"Disconnected while '{active.Row.Name}' was running. Check the module is back to normal.";
        AppendDiagnosticLog(OemOnboardTestResultText);
    }

    /// <summary>"SIMULATED — module answered 6F 01 48 03" or the negative response.</summary>
    public static string AnswerText(RawDiagnosticResponse answer)
    {
        var prefix = answer.IsSimulated ? "SIMULATED — " : "";
        if (!answer.IsNegative)
            return $"{prefix}module answered {Convert.ToHexString(answer.Data)}.";
        if (answer.Negative is { Name: "policyRefused" })
            return $"{prefix}refused by the safety gate; nothing was sent.";
        var nrc = answer.Negative;
        return nrc is null
            ? $"{prefix}module refused the request."
            : $"{prefix}module refused: NRC ${nrc.Nrc:X2} {nrc.Name}.";
    }

    private static async Task CloseQuietlyAsync(IRawDiagnosticChannel raw, DiagnosticChannelHandle handle)
    {
        try { await raw.CloseAsync(handle); }
        catch { /* best effort: the simulator channel holds no hardware */ }
    }

    private async Task<bool> ShowOnboardTestConfirmationAsync(OnboardTestRow row, OemTestPlan plan)
    {
        if (DialogXamlRoot is null)
            throw new InvalidOperationException("no window to show it in");

        var preconditions = row.Preconditions.Count == 0
            ? "The package lists no preconditions. Follow the manufacturer's procedure."
            : string.Join(Environment.NewLine, row.Preconditions.Select(p => "• " + p));
        var dialog = new ContentDialog
        {
            Title = $"Start test: {row.Name} (SIMULATOR)",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = OemOnboardTestSafetyText + "\n\nPreconditions:\n" + preconditions +
                           "\n\n" + plan.Reason + "\nRequest: " + Convert.ToHexString(plan.Start) +
                           "\n\nThis runs on the simulator only. Send the request?",
                },
            },
            PrimaryButtonText = "Start Test",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = DialogXamlRoot,
        };
        MainWindow.UseTouchButtons(dialog);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private sealed record ActiveOnboardTest(
        OnboardTestRow Row,
        OemTestPlan Plan,
        IRawDiagnosticChannel Channel,
        IRawDiagnosticChannel Raw,
        DiagnosticChannelHandle Handle);
}
