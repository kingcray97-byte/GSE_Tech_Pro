using System.Diagnostics;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.App.Controls;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Models;
using GseTechPro.Devices;
using GseTechPro.Devices.Ipc;
using GseTechPro.Devices.Writes;
using GseTechPro.Oem;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// Module resets and actuator tests on a real vehicle (ADR-017): Onboard Test › Start / Stop, and the administrator
/// switches on Setup › OEM Packages. The app only asks. The 32-bit host re-reads the package and the policy, builds
/// the bytes, checks the vehicle and decides; the checks here just explain a "no" earlier. The host also ends a
/// running test by itself at the time limit or when the app goes away; the countdown here only shows it.
/// </summary>
public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Shows the host's safety text, checklist and bytes; returns the ticked checklist ids after the technician held
    /// the confirm button, or null when cancelled. Replaceable for tests (no XamlRoot there).
    /// </summary>
    public Func<OnboardTestRow, PrepareWriteResult, Task<IReadOnlyList<string>?>>? ConfirmRealTestAsync { get; set; }

    /// <summary>Reads the administrator policy (for display only; the host reads it again). Replaceable for tests.</summary>
    public Func<DeviceWritePolicyState> LoadWritePolicy { get; set; } = () => DeviceWritePolicyFile.Load();

    /// <summary>Starts the elevated policy helper (Windows asks for an administrator). Replaceable for tests.</summary>
    public Func<string[], Task<int>> RunWritePolicyHelperAsync { get; set; } = StartWritePolicyHelperAsync;

    // ---------- Onboard Test › Start on a real vehicle ----------

    private bool IsRealVehicleConnected => IsConnected && _activeAdapter is not null and not SimulatedDiagnosticAdapter;

    /// <summary>How often the app asks the host about a running test. Settable for tests.</summary>
    public TimeSpan RealTestPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    private ActiveRealTest? _activeRealTest;

    private sealed record ActiveRealTest(OnboardTestRow Row, OemEcu Ecu, IDeviceWriteClient Client, string RunId);

    private static string SectionOf(OnboardTestRow row) =>
        row.Actuator is not null ? DeviceWriteRules.ActuatorsSection : DeviceWriteRules.ResetsSection;

    private static DeviceWritePlan RealTestPlan(OnboardTestRow row)
    {
        var capabilities = row.Package?.Capabilities ?? Array.Empty<string>();
        return row.Actuator is { } actuator
            ? DeviceWriteRules.ForActuator(actuator, row.PackageEcu, capabilities)
            : DeviceWriteRules.ForReset(row.Reset ?? new OemResetService(), row.PackageEcu, capabilities);
    }

    /// <summary>Why the selected test cannot run on the connected vehicle, or null when the host would be asked.</summary>
    private string? RealTestProblem(OnboardTestRow row)
    {
        var plan = RealTestPlan(row);
        if (!plan.Allowed)
            return plan.Reason;
        if (_activeAdapter is not IDeviceWriteClient)
            return "This vehicle interface cannot run resets or tests. Use a J2534 interface.";
        if (row.Package is not { } package || PackageReference(package.PackageId, package.Version.ToString()) is not { } reference)
            return "The installed package could not be read.";
        var policy = LoadWritePolicy();
        if (policy.Policy is null)
            return policy.Problem;
        return policy.Policy.Allows(reference, DeviceWriteRules.CapabilityOf(SectionOf(row))!) ? null : DeviceWritePolicyFile.NotAllowedReason;
    }

    /// <summary>Asks the host to check the function, shows its answer, and sends it once after confirmation. Never throws.</summary>
    private async Task StartRealTestAsync(OnboardTestRow row)
    {
        if (RealTestProblem(row) is { } problem)
        {
            OemOnboardTestResultText = $"{problem} Nothing was sent.";
            return;
        }

        var adapter = _activeAdapter!;
        var client = (IDeviceWriteClient)adapter;
        var channels = (IRawDiagnosticChannel)adapter;
        var ecu = row.PackageEcu!;
        var record = PackageReference(row.Package!.PackageId, row.Package.Version.ToString())! with
        {
            Section = SectionOf(row), RecordId = row.Actuator?.Id ?? row.Reset!.Id,
        };

        IsOnboardTestSending = true;
        OemOnboardTestResultText = "Checking the package and the vehicle…";
        DiagnosticChannelHandle? handle = null;
        var sending = false;
        var leftPage = false;
        try
        {
            handle = await channels.OpenChannelAsync(new DiagnosticChannelAddressing
            {
                Protocol = ProtocolType.UDS,
                RequestId = ecu.RequestId,
                ResponseId = ecu.ResponseId,
                IsExtended = ecu.IsExtended,
                EcuId = ecu.Id,
            });
            var prepared = await client.PrepareWriteAsync(handle, record);

            var confirm = ConfirmRealTestAsync ?? ShowRealTestConfirmationAsync;
            if (await confirm(row, prepared) is not { } ticked)
            {
                OemOnboardTestResultText = "Cancelled. Nothing was sent to the module.";
                return;
            }

            var payload = Convert.FromBase64String(prepared.PayloadBase64);
            AppendDiagnosticLog(
                $"{KindOf(row)} '{row.Name}' confirmed — Technician: {SelectedTechnician} | Module: {ecu.Name} | Request: {Convert.ToHexString(payload)}");
            OemOnboardTestResultText = "Sending the request and waiting for the module…";
            sending = true;
            var result = await client.SendWriteAsync(handle, record, payload, new WriteApproval
            {
                Nonce = Guid.NewGuid().ToString("N"),
                ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(WriteApproval.MaxValiditySeconds - 5),
                TechnicianId = SelectedTechnician ?? "",
                PayloadSha256 = Convert.ToHexString(SHA256.HashData(payload)),
                Record = record,
                PreconditionsAcknowledged = ticked,
            });

            OemOnboardTestResultText = RealTestResultText(result);
            StatusBannerMessage = $"{KindOf(row)} '{row.Name}': {(result.Outcome == WriteOutcomes.Accepted ? "accepted by the module" : "see the result")}.";
            AppendDiagnosticLog($"{KindOf(row)} '{row.Name}': {OemOnboardTestResultText} Audit id {result.AuditId}.");
            if (result.RunId is { } runId)
            {
                _activeRealTest = new ActiveRealTest(row, ecu, client, runId);
                IsOnboardTestRunning = true;
                _ = FollowRealTestAsync(_activeRealTest);
                leftPage = ActiveSectionKey != OemOnboardTestSectionKey;
            }
            if (result.Outcome == WriteOutcomes.Accepted)
                await RecordTestOnWorkOrderAsync(row, ecu);
        }
        catch (Exception ex)
        {
            OemOnboardTestResultText = !sending || IsRefusedBeforeSending(ex)
                ? $"Not sent: {ex.Message}"
                : $"{ex.Message} It is not certain whether the module carried it out. Check the module before trying again.";
            AppendDiagnosticLog($"{KindOf(row)} '{row.Name}': {OemOnboardTestResultText}");
        }
        finally
        {
            if (handle is not null)
                await CloseQuietlyAsync(channels, handle);
            IsOnboardTestSending = false;
        }

        // The technician left the page while the start was on its way, so Stop Test is out of reach.
        if (leftPage && _activeRealTest is { } active)
            await StopRealTestAsync(active);
    }

    private static string KindOf(OnboardTestRow row) => row.Actuator is not null ? "Actuator test" : "Module reset";

    /// <summary>Shows the time left until the test ends, however it ends. Never throws.</summary>
    private async Task FollowRealTestAsync(ActiveRealTest active)
    {
        var failures = 0;
        while (ReferenceEquals(_activeRealTest, active))
        {
            try
            {
                var status = await active.Client.GetWriteStatusAsync(active.RunId);
                failures = 0;
                if (!ReferenceEquals(_activeRealTest, active))
                    return;
                if (status.End is { } end)
                {
                    FinishRealTest(active, RealTestEndText(end));
                    return;
                }
                OnboardTestRunningText = $"Running: {active.Row.Name} — stops by itself in {status.SecondsLeft} s";
            }
            catch (Exception ex)
            {
                // One slow answer is no reason to worry; the host ends the test by itself in any case.
                if (++failures >= 3 && ReferenceEquals(_activeRealTest, active))
                {
                    FinishRealTest(active, $"The device program does not answer ({ex.Message}). It ends the test by itself when the connection is gone. {CheckModuleText}");
                    return;
                }
            }

            await Task.Delay(RealTestPollInterval);
        }
    }

    private const string CheckModuleText = "Check that the module is back to normal before using the equipment.";

    /// <summary>Stop Test on a real vehicle. Never throws.</summary>
    private async Task StopRealTestAsync(ActiveRealTest active)
    {
        IsOnboardTestSending = true;
        OemOnboardTestResultText = "Stopping…";
        try
        {
            var status = await active.Client.StopWriteAsync(active.RunId);
            FinishRealTest(active, status.End is { } end ? RealTestEndText(end) : $"The stop was not confirmed. {CheckModuleText}");
        }
        catch (Exception ex) when (ReferenceEquals(_activeRealTest, active))
        {
            // Still shown as running, so Stop Test can be pressed again.
            OemOnboardTestResultText = $"Stop failed: {ex.Message} Press Stop Test again. The device program also stops the test at its time limit.";
            AppendDiagnosticLog($"{KindOf(active.Row)} '{active.Row.Name}': {OemOnboardTestResultText}");
        }
        catch (Exception)
        {
            // It ended in the meantime; the result text already says how.
        }
        finally
        {
            IsOnboardTestSending = false;
        }
    }

    private void FinishRealTest(ActiveRealTest active, string text)
    {
        if (!ReferenceEquals(_activeRealTest, active))
            return;
        _activeRealTest = null;
        OnboardTestRunningText = "";
        IsOnboardTestRunning = false;
        OemOnboardTestResultText = text;
        StatusBannerMessage = $"{KindOf(active.Row)} '{active.Row.Name}': {text}";
        AppendDiagnosticLog($"{KindOf(active.Row)} '{active.Row.Name}' ended: {text}");
    }

    /// <summary>Why the test ended, and whether the module confirmed it.</summary>
    public static string RealTestEndText(WriteRunEnd end)
    {
        var why = end.Reason switch
        {
            WriteEndReasons.Technician => "Stopped.",
            WriteEndReasons.TimeLimit => "Stopped at the time limit.",
            WriteEndReasons.NoContact => "Stopped because the module no longer answered.",
            WriteEndReasons.StartUncertain => "A stop request was sent to be safe.",
            _ => "Stopped because the connection closed.",
        };
        return end.Outcome switch
        {
            WriteOutcomes.Accepted => $"{why} The module confirmed it.",
            WriteOutcomes.Refused => $"{why} The module refused the stop request (NRC ${end.Negative?.Nrc:X2} {end.Negative?.Name}); it may have finished already. {CheckModuleText}",
            _ => $"{why} The module did NOT confirm the stop. {CheckModuleText}",
        };
    }

    partial void OnActiveSectionKeyChanged(string value)
    {
        // Stop Test is only on this page, so leaving it ends a running test (ADR-017 §8).
        if (value != OemOnboardTestSectionKey && _activeRealTest is { } active && !IsOnboardTestSending)
            _ = StopRealTestAsync(active);
    }

    private static bool IsRefusedBeforeSending(Exception ex) => ex is HostIpcException
    {
        Code: HostErrorCodes.PolicyRefused or HostErrorCodes.PreconditionFailed or HostErrorCodes.ApprovalExpired
            or HostErrorCodes.ApprovalReused or HostErrorCodes.Unsupported,
    };

    /// <summary>Plain result text: what the module said, and whether it came back.</summary>
    public static string RealTestResultText(SendWriteResult result)
    {
        var prefix = result.IsSimulated ? "SIMULATED — " : "";
        if (result.Outcome == WriteOutcomes.Refused)
            return $"{prefix}The module refused: NRC ${result.Negative?.Nrc:X2} {result.Negative?.Name}. It was not tried again.";

        var answer = result.Outcome == WriteOutcomes.Accepted
            ? $"Accepted: the module answered {Convert.ToHexString(Convert.FromBase64String(result.DataBase64 ?? ""))}."
            : "The module gave no valid answer, so it is not certain whether it carried out the request.";
        if (result.RunId is not null)
            return $"{prefix}{answer} It is running. Press Stop Test to end it.";
        if (result.End is { } end)
            return $"{prefix}{answer} {RealTestEndText(end)}";
        var back = result.EcuAnsweredAfterwards switch
        {
            true => " It is answering again.",
            false => " It has not answered since. Check the module before using the equipment.",
            null => "",
        };
        return prefix + answer + back;
    }

    /// <summary>ADR-017 §7: the job's repair history also shows it, when a work order is open.</summary>
    private async Task RecordTestOnWorkOrderAsync(OnboardTestRow row, OemEcu ecu)
    {
        try
        {
            if (await ResolveActiveWorkOrderAsync() is not { } workOrder)
                return;
            var now = Clock.UtcNow;
            await _dataServices.Repairs.AddAsync(new Repair
            {
                Id = Guid.NewGuid().ToString("D"),
                WorkOrderId = workOrder.Id,
                Description = $"{KindOf(row)}: {row.Name} ({ecu.Name})",
                PerformedAt = now,
                PerformedBy = SelectedTechnician,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await ReloadWorkOrderOutcomesAndRepairsAsync(workOrder.Id);
        }
        catch (Exception ex)
        {
            AppendDiagnosticLog($"The entry was not added to the work order: {ex.Message}");
        }
    }

    private async Task<IReadOnlyList<string>?> ShowRealTestConfirmationAsync(OnboardTestRow row, PrepareWriteResult prepared)
    {
        if (DialogXamlRoot is null)
            throw new InvalidOperationException("There is no window to show the confirmation in.");
        return await RealTestDialog.ShowAsync(DialogXamlRoot, row, prepared);
    }

    /// <summary>Points at the installed package by the hash of its manifest; null when it cannot be read.</summary>
    private OemRecordRef? PackageReference(string packageId, string version)
    {
        if (_oemPackages?.RootPath is not { } root)
            return null;
        try
        {
            var manifest = File.ReadAllBytes(Path.Combine(root, packageId, version, OemPackageLayout.ManifestFile));
            return new OemRecordRef
            {
                PackageId = packageId, Version = version,
                ManifestSha256 = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant(),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------- Setup › OEM Packages: administrator switches ----------

    /// <summary>Switch for the package's module resets; hidden when none of them could run.</summary>
    public OemWriteSwitch ResetSwitch { get; } = new(DeviceWriteRules.ResetCapability, "Module resets", "reset");

    /// <summary>Switch for the package's actuator tests; hidden when none of them could run.</summary>
    public OemWriteSwitch ActuatorSwitch { get; } = new(DeviceWriteRules.ActuatorCapability, "Actuator tests", "actuator test");

    private OemWriteSwitch[] WriteSwitches => new[] { ResetSwitch, ActuatorSwitch };

    /// <summary>Counts the records that pass every check, so an administrator's approval would mean something.</summary>
    private void CountRunnableWrites(OemLoadedPackage? package)
    {
        OemEcu? Ecu(string? id) => package!.Ecus.FirstOrDefault(e => e.Id == id);
        ResetSwitch.Runnable = package?.Resets.Count(r => DeviceWriteRules.ForReset(r, Ecu(r.EcuId), package.Manifest.Capabilities).Allowed) ?? 0;
        ActuatorSwitch.Runnable = package?.Actuators.Count(t => DeviceWriteRules.ForActuator(t, Ecu(t.EcuId), package.Manifest.Capabilities).Allowed) ?? 0;
        RefreshWriteSwitches();
    }

    /// <summary>Re-reads the policy for the selected package.</summary>
    private void RefreshWriteSwitches()
    {
        var reference = SelectedOemPackage is { IsActive: true } row ? PackageReference(row.Id, row.Info.Version.ToString()) : null;
        var policy = reference is null ? null : LoadWritePolicy().Policy;
        foreach (var item in WriteSwitches)
        {
            item.Update(
                available: reference is not null && item.Runnable > 0,
                allowed: reference is not null && policy?.Allows(reference, item.Capability) == true);
        }
    }

    [RelayCommand]
    public Task ChangeResetPolicyAsync() => ChangeWritePolicyAsync(ResetSwitch);

    [RelayCommand]
    public Task ChangeActuatorPolicyAsync() => ChangeWritePolicyAsync(ActuatorSwitch);

    /// <summary>Flips one switch for the selected package and keeps the other. Windows asks for an administrator.</summary>
    private async Task ChangeWritePolicyAsync(OemWriteSwitch item)
    {
        if (!item.CanChange || SelectedOemPackage is not { } row ||
            PackageReference(row.Id, row.Info.Version.ToString()) is not { } reference)
            return;

        var allow = !item.IsAllowed;
        var wanted = WriteSwitches.Where(s => ReferenceEquals(s, item) ? allow : s.IsAllowed).Select(s => s.Capability).ToArray();
        foreach (var s in WriteSwitches)
            s.CanChange = false;
        try
        {
            var code = await RunWritePolicyHelperAsync(wanted.Length > 0
                ? WritePolicyArguments.Allow(reference, wanted)
                : WritePolicyArguments.Revoke(row.Id));
            RefreshWriteSwitches();
            OemPackagesStatusMessage = code != 0 || (ReferenceEquals(SelectedOemPackage, row) && item.IsAllowed != allow)
                ? "The setting was not changed. It needs a Windows administrator."
                : $"{item.Title} are {(allow ? "now" : "no longer")} allowed on real vehicles for {row.Title}.";
        }
        catch (Exception ex)
        {
            RefreshWriteSwitches();
            OemPackagesStatusMessage = $"The setting was not changed: {ex.Message}";
        }

        RefreshOnboardTestPlan(); // a test selected earlier may have become available, or not
        AppendDiagnosticLog($"OEM write setting for {row.Title}: {OemPackagesStatusMessage}");
    }

    private static async Task<int> StartWritePolicyHelperAsync(string[] arguments)
    {
        var start = new ProcessStartInfo(HostProcess.FindHostExecutable())
        {
            UseShellExecute = true, // needed for the Windows administrator prompt
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The helper did not start.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}

/// <summary>One administrator switch on Setup › OEM Packages: what it covers, whether it is on, and its button.</summary>
public sealed partial class OemWriteSwitch(string capability, string title, string noun) : ObservableObject
{
    public string Capability => capability;
    public string Title => title;
    public int Runnable { get; set; }
    public bool IsAllowed { get; private set; }

    [ObservableProperty]
    private string _text = "";

    [ObservableProperty]
    private string _buttonText = "";

    [ObservableProperty]
    private bool _canChange;

    [ObservableProperty]
    private Microsoft.UI.Xaml.Visibility _visibility = Microsoft.UI.Xaml.Visibility.Collapsed;

    public void Update(bool available, bool allowed)
    {
        IsAllowed = allowed;
        var count = Runnable == 1 ? $"1 {noun}" : $"{Runnable} {noun}s";
        Text = allowed
            ? $"{title} on real vehicles: allowed for this version of the package ({count}). Each one still needs its checks and a technician's confirmation."
            : $"{title} on real vehicles: off. An administrator can allow the {count} in this version of the package.";
        ButtonText = allowed ? $"Stop allowing {noun}s" : $"Allow {noun}s…";
        CanChange = available;
        Visibility = available ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }
}
