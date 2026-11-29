using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using GseTechPro.Core.Enums;
using GseTechPro.Core.Units;
using GseTechPro.Core.Models;
using GseTechPro.Data;

namespace GseTechPro.App.Services;

/// <summary>
/// What setup wrote to <c>%ProgramData%\GSE Tech Pro\first-run-config.json</c> (from a silent install's
/// <c>/CONFIG</c> INI, or blanks for an interactive install). See <c>installer/GSE-Tech-Pro-Setup.iss</c>
/// <c>WriteFirstRunConfig</c> and <c>installer/config-template.ini</c>.
/// </summary>
public sealed record FirstRunConfig
{
    /// <summary>Setup's file: machine-wide, so every technician account on the tablet reads the same one.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GSE Tech Pro", "first-run-config.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string ShopName { get; init; } = "";

    /// <summary>"imperial" or "metric" (anything else is ignored).</summary>
    public string DefaultUnitSystem { get; init; } = "";

    /// <summary>Setup's data folder override. Not supported by the app yet (the database stays per user).</summary>
    public string DataDir { get; init; } = "";

    public IReadOnlyList<string> Technicians { get; init; } = Array.Empty<string>();

    /// <summary>Devices the station is set up for (config-template ids such as "rlink-x3"); shown, not auto-selected.</summary>
    public IReadOnlyList<string> Devices { get; init; } = Array.Empty<string>();

    public bool InstallLocalModel { get; init; } = true;

    [JsonPropertyName("allow_cloud_ai")]
    public bool AllowCloudAi { get; init; }

    public string ShopServerUrl { get; init; } = "";

    public bool CheckUpdatesOnStartup { get; init; }

    /// <summary>SHA-256 of the file's bytes: a config is applied once per technician account, and again when IT changes it.</summary>
    [JsonIgnore]
    public string ContentHash { get; init; } = "";

    /// <summary>True when the file carries nothing for the app to apply (an interactive install writes blanks).</summary>
    [JsonIgnore]
    public bool HasValues =>
        !string.IsNullOrWhiteSpace(ShopName) || ParseUnitSystem(DefaultUnitSystem) is not null ||
        Technicians.Any(t => !string.IsNullOrWhiteSpace(t)) || Devices.Any(d => !string.IsNullOrWhiteSpace(d));

    /// <summary>Reads setup's file. Null (and no error) when there is none; null with an error when it cannot be read.</summary>
    public static FirstRunConfig? TryLoad(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
                return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 256 * 1024)
            {
                error = "first-run-config.json is too large.";
                return null;
            }

            var config = JsonSerializer.Deserialize<FirstRunConfig>(bytes, Json) ?? new FirstRunConfig();
            return config with
            {
                ShopName = (config.ShopName ?? "").Trim(),
                DefaultUnitSystem = (config.DefaultUnitSystem ?? "").Trim(),
                DataDir = (config.DataDir ?? "").Trim(),
                ShopServerUrl = (config.ShopServerUrl ?? "").Trim(),
                Technicians = FirstRunSetupService.CleanNames(config.Technicians ?? Array.Empty<string>()),
                Devices = FirstRunSetupService.CleanNames(config.Devices ?? Array.Empty<string>()),
                ContentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"first-run-config.json could not be read: {ex.Message}";
            return null;
        }
    }

    public static UnitSystem? ParseUnitSystem(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "imperial" => UnitSystem.Imperial,
        "metric" => UnitSystem.Metric,
        _ => null,
    };
}

/// <summary>The shop setup values the wizard edits and <see cref="FirstRunSetupService.ApplyAsync"/> saves.</summary>
public sealed record FirstRunValues
{
    public string ShopName { get; init; } = "";
    public UnitSystem UnitSystem { get; init; } = UnitSystem.Imperial;
    public IReadOnlyList<string> Technicians { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Devices { get; init; } = Array.Empty<string>();
    public bool? CheckUpdatesOnStartup { get; init; }
}

/// <summary>What an apply changed, in plain lines for the status banner and the diagnostic log.</summary>
public sealed record FirstRunApplyResult(IReadOnlyList<string> Changes, IReadOnlyList<string> Notes)
{
    public bool Changed => Changes.Count > 0;
}

/// <summary>
/// Applies shop setup (setup's first-run config, or the first-run wizard) to this technician account's database:
/// the shop's name and unit system, technicians (added, never removed), the station's expected devices and the
/// update preference. Nothing about AI routing is changed here: cloud AI stays off until an administrator allows it.
/// </summary>
public sealed class FirstRunSetupService(DataServices data)
{
    /// <summary>SHA-256 of the last setup config applied (or dismissed) in this database.</summary>
    public const string AppliedConfigHashKey = "setup.first_run_config_sha256";

    /// <summary>Devices the station was set up for (from setup); informational.</summary>
    public const string StationDevicesKey = "setup.station_devices";

    /// <summary>The "Check for updates on startup" choice from setup (no update checker reads it yet).</summary>
    public const string CheckUpdatesKey = "updates.check_on_startup";

    public const int MaxNames = 50;
    public const int MaxNameLength = 100;

    /// <summary>The values the database holds now (shop, active technicians, saved devices).</summary>
    public async Task<FirstRunValues> LoadCurrentAsync(CancellationToken cancellationToken = default)
    {
        var shop = (await data.Shops.GetAllAsync(cancellationToken)).FirstOrDefault();
        var techs = await data.Technicians.GetAllAsync(cancellationToken);
        var devices = await data.Settings.GetAsync<List<string>?>(StationDevicesKey, null, cancellationToken);
        return new FirstRunValues
        {
            ShopName = shop?.Name ?? "",
            UnitSystem = shop?.DefaultUnitSystem ?? UnitSystem.Imperial,
            Technicians = techs.Where(t => t.Active && t.DeletedAt is null).Select(t => t.DisplayName).ToList(),
            Devices = devices ?? new List<string>(),
        };
    }

    /// <summary>True when this database already applied (or dismissed) the config with <paramref name="hash"/>.</summary>
    public async Task<bool> IsHandledAsync(string hash, CancellationToken cancellationToken = default) =>
        string.Equals(await data.Settings.GetAsync<string?>(AppliedConfigHashKey, null, cancellationToken), hash,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Records that the config with <paramref name="hash"/> was handled, so it is not applied again.</summary>
    public Task MarkHandledAsync(string hash, CancellationToken cancellationToken = default) =>
        data.Settings.SetAsync(AppliedConfigHashKey, hash, cancellationToken);

    /// <summary>
    /// Merges setup's config over the current values: a blank or unknown field keeps the current value, and
    /// setup's technicians are added to the current ones.
    /// </summary>
    public static FirstRunValues Merge(FirstRunValues current, FirstRunConfig config) => current with
    {
        ShopName = string.IsNullOrWhiteSpace(config.ShopName) ? current.ShopName : config.ShopName,
        UnitSystem = FirstRunConfig.ParseUnitSystem(config.DefaultUnitSystem) ?? current.UnitSystem,
        Technicians = CleanNames(current.Technicians.Concat(config.Technicians)),
        Devices = config.Devices.Count > 0 ? config.Devices : current.Devices,
        CheckUpdatesOnStartup = config.CheckUpdatesOnStartup,
    };

    /// <summary>Notes about config fields the app does not apply (so IT is told rather than ignored).</summary>
    public static IReadOnlyList<string> NotesFor(FirstRunConfig config)
    {
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.DataDir))
            notes.Add($"The setup data folder ({config.DataDir}) is not used yet: each technician's database stays in their own profile.");
        if (config.AllowCloudAi)
            notes.Add("Setup allows cloud AI, but it stays off until an administrator turns it on in Settings › AI service.");
        return notes;
    }

    /// <summary>
    /// Saves <paramref name="values"/>: shop name and unit system, adds technicians that are not listed yet
    /// (case-insensitive; nobody is removed), and stores the devices and update preference.
    /// </summary>
    public async Task<FirstRunApplyResult> ApplyAsync(
        FirstRunValues values, IReadOnlyList<string>? notes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var changes = new List<string>();

        var shop = (await data.Shops.GetAllAsync(cancellationToken)).FirstOrDefault();
        var name = values.ShopName.Trim();
        if (name.Length > MaxNameLength)
            name = name[..MaxNameLength];
        if (shop is null)
        {
            shop = new Shop { Name = name.Length > 0 ? name : "Default Shop", DefaultUnitSystem = values.UnitSystem };
            await data.Shops.AddAsync(shop, cancellationToken);
            changes.Add($"Shop set to \"{shop.Name}\".");
        }
        else
        {
            var newName = name.Length > 0 ? name : shop.Name;
            if (newName != shop.Name || values.UnitSystem != shop.DefaultUnitSystem)
            {
                await data.Shops.UpdateAsync(shop with
                {
                    Name = newName,
                    DefaultUnitSystem = values.UnitSystem,
                    UpdatedAt = Clock.UtcNow,
                }, cancellationToken);
                if (newName != shop.Name)
                    changes.Add($"Shop name set to \"{newName}\".");
                if (values.UnitSystem != shop.DefaultUnitSystem)
                    changes.Add($"Units set to {(values.UnitSystem == UnitSystem.Metric ? "metric" : "imperial")}.");
                shop = shop with { Name = newName, DefaultUnitSystem = values.UnitSystem };
            }
        }

        var existing = (await data.Technicians.GetAllAsync(cancellationToken))
            .Where(t => t.DeletedAt is null)
            .Select(t => t.DisplayName.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var tech in CleanNames(values.Technicians))
        {
            if (!existing.Add(tech))
                continue;
            await data.Technicians.AddAsync(new Technician
            {
                ShopId = shop.Id,
                DisplayName = tech,
                Role = TechnicianRole.Tech,
            }, cancellationToken);
            added++;
        }
        if (added > 0)
            changes.Add(added == 1 ? "Added 1 technician." : $"Added {added} technicians.");

        var devices = CleanNames(values.Devices).ToList();
        var savedDevices = await data.Settings.GetAsync<List<string>?>(StationDevicesKey, null, cancellationToken) ?? new List<string>();
        if (!devices.SequenceEqual(savedDevices, StringComparer.Ordinal))
        {
            await data.Settings.SetAsync(StationDevicesKey, devices, cancellationToken);
            if (devices.Count > 0)
                changes.Add($"Station devices noted: {string.Join(", ", devices)}.");
        }

        if (values.CheckUpdatesOnStartup is { } check)
            await data.Settings.SetAsync(CheckUpdatesKey, check, cancellationToken);

        return new FirstRunApplyResult(changes, notes ?? Array.Empty<string>());
    }

    /// <summary>Trims, drops blanks and duplicates (case-insensitive, first spelling kept), caps count and length.</summary>
    public static IReadOnlyList<string> CleanNames(IEnumerable<string?> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in names)
        {
            var name = (raw ?? "").Trim();
            if (name.Length == 0)
                continue;
            if (name.Length > MaxNameLength)
                name = name[..MaxNameLength];
            if (seen.Add(name))
                result.Add(name);
            if (result.Count == MaxNames)
                break;
        }

        return result;
    }
}
