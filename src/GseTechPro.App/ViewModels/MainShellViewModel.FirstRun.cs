using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GseTechPro.App.Services;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Units;

namespace GseTechPro.App.ViewModels;

/// <summary>What the first-run / shop setup dialog edits (bound by MainWindow's dialog).</summary>
public sealed partial class FirstRunWizardModel : ObservableObject
{
    [ObservableProperty]
    private string _shopName = "";

    [ObservableProperty]
    private bool _isMetric;

    /// <summary>One technician per line; names already in the list are kept, new lines are added.</summary>
    [ObservableProperty]
    private string _techniciansText = "";

    /// <summary>"rlink-x3, picoscope" from setup, or a note that none were listed.</summary>
    public string DevicesText { get; init; } = "";

    /// <summary>Setup fields the app does not apply, said plainly.</summary>
    public string NotesText { get; init; } = "";

    public bool HasNotes => NotesText.Length > 0;

    public IReadOnlyList<string> Devices { get; init; } = Array.Empty<string>();

    public bool? CheckUpdatesOnStartup { get; init; }

    public FirstRunValues ToValues() => new()
    {
        ShopName = ShopName,
        UnitSystem = IsMetric ? UnitSystem.Metric : UnitSystem.Imperial,
        Technicians = FirstRunSetupService.CleanNames(TechniciansText.Split('\n')),
        Devices = Devices,
        CheckUpdatesOnStartup = CheckUpdatesOnStartup,
    };

    public static FirstRunWizardModel From(FirstRunValues values, IReadOnlyList<string> notes) => new()
    {
        ShopName = values.ShopName == "Default Shop" ? "" : values.ShopName, // the seed's placeholder is not a name
        IsMetric = values.UnitSystem == UnitSystem.Metric,
        TechniciansText = string.Join(Environment.NewLine, values.Technicians),
        Devices = values.Devices,
        DevicesText = values.Devices.Count == 0
            ? "No devices were listed in setup. Pick the default VCI in Settings › Vehicle interfaces."
            : $"Setup lists: {string.Join(", ", values.Devices)}. Pick the default VCI in Settings › Vehicle interfaces once it is connected.",
        NotesText = string.Join(Environment.NewLine, notes),
        CheckUpdatesOnStartup = values.CheckUpdatesOnStartup,
    };
}

// First start after setup (Phase 8): setup writes %ProgramData%\GSE Tech Pro\first-run-config.json and, after an
// interactive install, starts the app with --first-run-wizard. A silent install's values are applied without asking.
public sealed partial class MainShellViewModel
{
    /// <summary>Command-line switch setup passes after an interactive install.</summary>
    public const string FirstRunWizardSwitch = "--first-run-wizard";

    /// <summary>Set by MainWindow: shows the shop setup dialog; true = Save, false = Skip.</summary>
    public Func<FirstRunWizardModel, Task<bool>>? ShowFirstRunWizardAsync { get; set; }

    /// <summary>Setup's config path (tests point it elsewhere).</summary>
    public string FirstRunConfigPath { get; set; } = FirstRunConfig.DefaultPath;

    /// <summary>True when the command line asks for the first-run wizard.</summary>
    public static bool WantsFirstRunWizard(IEnumerable<string> args) =>
        args.Any(a => string.Equals(a?.Trim(), FirstRunWizardSwitch, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs once at startup, after the database is ready. With <paramref name="wizardRequested"/> the dialog opens,
    /// pre-filled from setup's config and the database. Without it, a config this account has not applied yet is
    /// applied as is (silent install). A config is handled once per account; a changed file is applied again.
    /// Never throws.
    /// </summary>
    public async Task<FirstRunApplyResult?> RunFirstRunAsync(bool wizardRequested)
    {
        try
        {
            var config = FirstRunConfig.TryLoad(FirstRunConfigPath, out var error);
            if (error is not null)
                AppendDiagnosticLog(error);

            var service = new FirstRunSetupService(_dataServices);
            var handled = config is not null && await service.IsHandledAsync(config.ContentHash);
            if (!wizardRequested && (config is null || handled || !config.HasValues))
            {
                // Nothing new from setup (or blanks only, from an interactive install that was not followed by the wizard).
                if (config is not null && !handled && !config.HasValues)
                    await service.MarkHandledAsync(config.ContentHash);
                return null;
            }

            var current = await service.LoadCurrentAsync();
            var merged = config is null ? current : FirstRunSetupService.Merge(current, config);
            var notes = config is null ? Array.Empty<string>() : FirstRunSetupService.NotesFor(config);

            FirstRunApplyResult? result = null;
            if (wizardRequested && ShowFirstRunWizardAsync is { } show)
            {
                var model = FirstRunWizardModel.From(merged, notes);
                if (await show(model))
                    result = await service.ApplyAsync(model.ToValues(), notes);
                else if (config is { HasValues: true } && !handled)
                    result = await service.ApplyAsync(merged, notes); // Skip still applies what IT put in setup
            }
            else if (config is { HasValues: true } && !handled)
            {
                result = await service.ApplyAsync(merged, notes);
            }

            if (config is not null)
                await service.MarkHandledAsync(config.ContentHash);

            if (result is not null)
                await ReportFirstRunResultAsync(result);
            return result;
        }
        catch (Exception ex)
        {
            AppendDiagnosticLog($"Shop setup from the installer was not applied: {ex.Message}");
            return null;
        }
    }

    /// <summary>Setup › Shop setup…: the same dialog, any time (shop name, units, technicians).</summary>
    [RelayCommand]
    public async Task OpenShopSetupAsync()
    {
        if (ShowFirstRunWizardAsync is not { } show)
            return;
        try
        {
            var service = new FirstRunSetupService(_dataServices);
            var model = FirstRunWizardModel.From(await service.LoadCurrentAsync(), Array.Empty<string>());
            if (!await show(model))
                return;
            var result = await service.ApplyAsync(model.ToValues());
            await ReportFirstRunResultAsync(result);
            if (!result.Changed)
                StatusBannerMessage = "Shop setup saved. Nothing changed.";
        }
        catch (Exception ex)
        {
            ReportError("Shop setup failed", ex);
        }
    }

    private async Task ReportFirstRunResultAsync(FirstRunApplyResult result)
    {
        foreach (var line in result.Changes.Concat(result.Notes))
            AppendDiagnosticLog($"Shop setup: {line}");
        if (result.Changed)
            await ReloadDatabaseRecordsAsync();
        if (!result.Changed && result.Notes.Count == 0)
            return;

        var parts = new List<string>();
        if (result.Changed)
            parts.Add("Shop setup applied: " + string.Join(" ", result.Changes));
        parts.AddRange(result.Notes);
        StatusBannerMessage = string.Join(" ", parts);
    }
}
