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
/// Module resets on a real vehicle (ADR-017, first slice): Onboard Test › Start for an ECU reset, and the
/// administrator switch on Setup › OEM Packages. The app only asks. The 32-bit host re-reads the package and the
/// policy, builds the bytes, checks the vehicle and decides; the checks here just explain a "no" earlier.
/// </summary>
public sealed partial class MainShellViewModel
{
    /// <summary>
    /// Shows the host's safety text, checklist and bytes; returns the ticked checklist ids after the technician held
    /// the confirm button, or null when cancelled. Replaceable for tests (no XamlRoot there).
    /// </summary>
    public Func<OnboardTestRow, PrepareWriteResult, Task<IReadOnlyList<string>?>>? ConfirmRealResetAsync { get; set; }

    /// <summary>Reads the administrator policy (for display only; the host reads it again). Replaceable for tests.</summary>
    public Func<DeviceWritePolicyState> LoadWritePolicy { get; set; } = () => DeviceWritePolicyFile.Load();

    /// <summary>Starts the elevated policy helper (Windows asks for an administrator). Replaceable for tests.</summary>
    public Func<string[], Task<int>> RunWritePolicyHelperAsync { get; set; } = StartWritePolicyHelperAsync;

    // ---------- Onboard Test › Start on a real vehicle ----------

    private bool IsRealVehicleConnected => IsConnected && _activeAdapter is not null and not SimulatedDiagnosticAdapter;

    /// <summary>Why the selected test cannot run on the connected vehicle, or null when the host would be asked.</summary>
    private string? RealResetProblem(OnboardTestRow row)
    {
        if (row.Reset is not { } reset)
            return "Actuator tests run on the simulator only for now (ADR-017 phase B).";
        var plan = DeviceWriteRules.ForReset(reset, row.PackageEcu, row.Package?.Capabilities ?? Array.Empty<string>());
        if (!plan.Allowed)
            return plan.Reason;
        if (_activeAdapter is not IDeviceWriteClient)
            return "This vehicle interface cannot run resets. Use a J2534 interface.";
        if (row.Package is not { } package || PackageReference(package.PackageId, package.Version.ToString()) is not { } reference)
            return "The installed package could not be read.";
        var policy = LoadWritePolicy();
        if (policy.Policy is null)
            return policy.Problem;
        return policy.Policy.Allows(reference, DeviceWriteRules.ResetCapability) ? null : DeviceWritePolicyFile.NotAllowedReason;
    }

    /// <summary>Asks the host to check the reset, shows its answer, and sends it once after confirmation. Never throws.</summary>
    private async Task StartRealResetAsync(OnboardTestRow row)
    {
        if (RealResetProblem(row) is { } problem)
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
            Section = DeviceWriteRules.ResetsSection, RecordId = row.Reset!.Id,
        };

        IsOnboardTestSending = true;
        OemOnboardTestResultText = "Checking the package and the vehicle…";
        DiagnosticChannelHandle? handle = null;
        var sending = false;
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

            var confirm = ConfirmRealResetAsync ?? ShowRealResetConfirmationAsync;
            if (await confirm(row, prepared) is not { } ticked)
            {
                OemOnboardTestResultText = "Cancelled. Nothing was sent to the module.";
                return;
            }

            var payload = Convert.FromBase64String(prepared.PayloadBase64);
            AppendDiagnosticLog(
                $"Module reset '{row.Name}' confirmed — Technician: {SelectedTechnician} | Module: {ecu.Name} | Request: {Convert.ToHexString(payload)}");
            OemOnboardTestResultText = "Sending the reset and waiting for the module…";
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

            OemOnboardTestResultText = RealResetResultText(result);
            StatusBannerMessage = $"Module reset '{row.Name}': {(result.Outcome == WriteOutcomes.Accepted ? "accepted by the module" : "see the result")}.";
            AppendDiagnosticLog($"Module reset '{row.Name}': {OemOnboardTestResultText} Audit id {result.AuditId}.");
            if (result.Outcome == WriteOutcomes.Accepted)
                await RecordResetOnWorkOrderAsync(row, ecu);
        }
        catch (Exception ex)
        {
            OemOnboardTestResultText = !sending || IsRefusedBeforeSending(ex)
                ? $"Not sent: {ex.Message}"
                : $"{ex.Message} It is not certain whether the module reset. Check the module before trying again.";
            AppendDiagnosticLog($"Module reset '{row.Name}': {OemOnboardTestResultText}");
        }
        finally
        {
            if (handle is not null)
                await CloseQuietlyAsync(channels, handle);
            IsOnboardTestSending = false;
        }
    }

    private static bool IsRefusedBeforeSending(Exception ex) => ex is HostIpcException
    {
        Code: HostErrorCodes.PolicyRefused or HostErrorCodes.PreconditionFailed or HostErrorCodes.ApprovalExpired
            or HostErrorCodes.ApprovalReused or HostErrorCodes.Unsupported,
    };

    /// <summary>Plain result text: what the module said, and whether it came back.</summary>
    public static string RealResetResultText(SendWriteResult result)
    {
        var prefix = result.IsSimulated ? "SIMULATED — " : "";
        if (result.Outcome == WriteOutcomes.Refused)
            return $"{prefix}The module refused: NRC ${result.Negative?.Nrc:X2} {result.Negative?.Name}. It was not tried again.";

        var answer = result.Outcome == WriteOutcomes.Accepted
            ? $"Reset accepted: the module answered {Convert.ToHexString(Convert.FromBase64String(result.DataBase64 ?? ""))}."
            : "The module gave no valid answer, so it is not certain whether it reset.";
        var back = result.EcuAnsweredAfterwards switch
        {
            true => " It is answering again.",
            false => " It has not answered since. Check the module before using the equipment.",
            null => "",
        };
        return prefix + answer + back;
    }

    /// <summary>ADR-017 §7: the job's repair history also shows the reset, when a work order is open.</summary>
    private async Task RecordResetOnWorkOrderAsync(OnboardTestRow row, OemEcu ecu)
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
                Description = $"Module reset: {row.Name} ({ecu.Name})",
                PerformedAt = now,
                PerformedBy = SelectedTechnician,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await ReloadWorkOrderOutcomesAndRepairsAsync(workOrder.Id);
        }
        catch (Exception ex)
        {
            AppendDiagnosticLog($"The reset was not added to the work order: {ex.Message}");
        }
    }

    private async Task<IReadOnlyList<string>?> ShowRealResetConfirmationAsync(OnboardTestRow row, PrepareWriteResult prepared)
    {
        if (DialogXamlRoot is null)
            throw new InvalidOperationException("There is no window to show the confirmation in.");
        return await RealResetDialog.ShowAsync(DialogXamlRoot, row, prepared);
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

    // ---------- Setup › OEM Packages: administrator switch ----------

    /// <summary>"Resets on real vehicles: …" for the selected package; empty when it has no reset that could run.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OemResetPolicyVisibility))]
    private string _oemResetPolicyText = "";

    [ObservableProperty]
    private string _oemResetPolicyButtonText = "";

    [ObservableProperty]
    private bool _canChangeOemResetPolicy;

    private bool _oemResetsAllowed;
    private int _oemRunnableResets;

    /// <summary>Resets in the package that pass every record check, so an administrator's approval would mean something.</summary>
    private static int CountRunnableResets(OemLoadedPackage package) => package.Resets.Count(r =>
        DeviceWriteRules.ForReset(r, package.Ecus.FirstOrDefault(e => e.Id == r.EcuId), package.Manifest.Capabilities).Allowed);

    public Microsoft.UI.Xaml.Visibility OemResetPolicyVisibility =>
        OemResetPolicyText.Length == 0 ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>Re-reads the policy for the selected package.</summary>
    private void RefreshOemResetPolicy()
    {
        var row = SelectedOemPackage;
        _oemResetsAllowed = false;
        if (_oemRunnableResets == 0 || row is not { IsActive: true } || PackageReference(row.Id, row.Info.Version.ToString()) is not { } reference)
        {
            OemResetPolicyText = "";
            CanChangeOemResetPolicy = false;
            return;
        }

        var state = LoadWritePolicy();
        _oemResetsAllowed = state.Policy?.Allows(reference, DeviceWriteRules.ResetCapability) == true;
        OemResetPolicyText = _oemResetsAllowed
            ? $"Module resets on real vehicles: allowed for this version of the package ({Plural(_oemRunnableResets, "reset")}). Each reset still needs its checks and a technician's confirmation."
            : $"Module resets on real vehicles: off. An administrator can allow the {Plural(_oemRunnableResets, "reset")} in this version of the package.";
        OemResetPolicyButtonText = _oemResetsAllowed ? "Stop allowing resets" : "Allow resets…";
        CanChangeOemResetPolicy = true;
    }

    /// <summary>Allows or stops allowing resets for the selected package. Windows asks for an administrator.</summary>
    [RelayCommand]
    public async Task ChangeOemResetPolicyAsync()
    {
        if (!CanChangeOemResetPolicy || SelectedOemPackage is not { } row ||
            PackageReference(row.Id, row.Info.Version.ToString()) is not { } reference)
            return;

        var allow = !_oemResetsAllowed;
        CanChangeOemResetPolicy = false;
        try
        {
            var code = await RunWritePolicyHelperAsync(allow
                ? WritePolicyArguments.Allow(reference, DeviceWriteRules.ResetCapability)
                : WritePolicyArguments.Revoke(row.Id));
            RefreshOemResetPolicy();
            OemPackagesStatusMessage = code != 0 || (ReferenceEquals(SelectedOemPackage, row) && _oemResetsAllowed != allow)
                ? "The setting was not changed. It needs a Windows administrator."
                : allow ? $"Module resets are allowed for {row.Title}." : $"Module resets are no longer allowed for {row.Name}.";
        }
        catch (Exception ex)
        {
            RefreshOemResetPolicy();
            OemPackagesStatusMessage = $"The setting was not changed: {ex.Message}";
        }

        RefreshOnboardTestPlan(); // a test selected earlier may have become available, or not
        AppendDiagnosticLog($"OEM reset setting for {row.Title}: {OemPackagesStatusMessage}");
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
