using System.Security.Cryptography;
using System.Text.Json;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Oem;

/// <summary>
/// Reads the <c>vehicles.json</c> of every active package (hash-verified against its manifest) so the
/// vehicle selector can offer package vehicles. Results are cached per (package, version).
/// </summary>
public sealed class OemPackageVehicleProvider
{
    private readonly IOemPackageStore _store;
    private readonly object _gate = new();
    private readonly Dictionary<string, IReadOnlyList<OemVehicleEntry>> _cache = new(StringComparer.Ordinal);

    public OemPackageVehicleProvider(IOemPackageStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Vehicles from all active packages (off the calling thread).</summary>
    public Task<IReadOnlyList<OemVehicleEntry>> GetVehiclesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(GetVehicles, cancellationToken);

    /// <summary>Vehicles from all active packages.</summary>
    public IReadOnlyList<OemVehicleEntry> GetVehicles()
    {
        var result = new List<OemVehicleEntry>();
        foreach (var info in _store.List().Where(i => i.IsActive))
        {
            var key = $"{info.Id}@{info.Version}";
            IReadOnlyList<OemVehicleEntry>? entries;
            lock (_gate)
                _cache.TryGetValue(key, out entries);
            if (entries is null)
            {
                entries = ReadVehicles(info.InstallPath);
                lock (_gate)
                    _cache[key] = entries;
            }

            result.AddRange(entries);
        }

        return result;
    }

    /// <summary>The makes and regions each active package says it is for (manifests only).</summary>
    public IReadOnlyList<OemMatchRules> GetMatchRules() =>
        _store.List().Where(i => i.IsActive).Select(i => ReadManifest(i.InstallPath)?.Match).OfType<OemMatchRules>().ToArray();

    private static OemPackageManifest? ReadManifest(string installPath)
    {
        try
        {
            return OemPackageJson.DeserializeManifest(File.ReadAllText(Path.Combine(installPath, OemPackageLayout.ManifestFile)));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IReadOnlyList<OemVehicleEntry> ReadVehicles(string installPath)
    {
        try
        {
            var manifest = OemPackageJson.DeserializeManifest(File.ReadAllText(Path.Combine(installPath, OemPackageLayout.ManifestFile)));
            var listed = manifest?.Files.FirstOrDefault(f => f.Path == OemPackageLayout.VehiclesFile);
            if (listed is null)
                return Array.Empty<OemVehicleEntry>();

            var bytes = File.ReadAllBytes(Path.Combine(installPath, OemPackageLayout.VehiclesFile));
            var hex = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(hex, listed.Sha256, StringComparison.OrdinalIgnoreCase))
                return Array.Empty<OemVehicleEntry>();

            return JsonSerializer.Deserialize<List<OemVehicleEntry>>(bytes, OemPackageJson.Options)
                       ?.Where(v => !string.IsNullOrWhiteSpace(v.Make) && !string.IsNullOrWhiteSpace(v.Model)).ToArray()
                   ?? Array.Empty<OemVehicleEntry>();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Array.Empty<OemVehicleEntry>();
        }
    }
}

/// <summary>
/// <see cref="IVehicleCatalog"/> decorator that adds package vehicles to the seeded catalog. Wrap the
/// app's catalog with it and call <see cref="LoadAsync"/> again after a packages reload to refresh.
/// </summary>
public sealed class PackageVehicleCatalog : IVehicleCatalog
{
    /// <summary>The only model offered (under "Year not specified") for a make whose package lists no vehicles.</summary>
    public const string ModelNotListedText = "Model not listed";

    private readonly IVehicleCatalog _inner;
    private readonly OemPackageVehicleProvider _provider;
    private volatile IReadOnlyList<OemVehicleEntry> _entries = Array.Empty<OemVehicleEntry>();

    public PackageVehicleCatalog(IVehicleCatalog inner, OemPackageVehicleProvider provider)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _inner.LoadAsync(cancellationToken).ConfigureAwait(false);
        var entries = (await _provider.GetVehiclesAsync(cancellationToken).ConfigureAwait(false)).ToList();
        var rules = await Task.Run(_provider.GetMatchRules, cancellationToken).ConfigureAwait(false);

        // A package that lists no vehicles for one of its makes would be out of reach in the selector.
        foreach (var (make, region) in rules.SelectMany(r => (r.Makes ?? Array.Empty<string>())
                     .SelectMany(m => (r.Regions ?? Array.Empty<VehicleRegion>()).Take(1).Select(g => (m.Trim(), g)))))
        {
            var known = Enum.GetValues<VehicleRegion>().Where(g => (g == VehicleRegion.HeavyDuty) == (region == VehicleRegion.HeavyDuty))
                .Any(g => _inner.GetMakes(g).Any(m => Same(m.Name, make)) || entries.Any(e => e.Region == g && Same(e.Make, make)));
            if (!known)
                entries.Add(new OemVehicleEntry { Make = make, Model = ModelNotListedText, Region = region });
        }

        _entries = entries;
    }

    /// <inheritdoc />
    public IReadOnlyList<VehicleYear> GetYears()
    {
        var inner = _inner.GetYears();
        var extra = _entries.Where(e => e.Year is not null).Select(e => e.Year!.Value)
            .Except(inner.Select(y => y.Year)).Distinct().ToArray();
        if (extra.Length == 0)
            return inner;
        return inner.Select(y => y.Year).Concat(extra).Distinct().OrderByDescending(y => y)
            .Select(y => new VehicleYear { Year = y }).ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null)
    {
        var inner = _inner.GetMakes(region, year);
        var extra = _entries.Where(e => e.Region == region && (year is null || e.Year == year)).Select(e => e.Make.Trim());
        return Merge(inner.Select(m => m.Name), extra).Select(n => new VehicleMake { Name = n }).ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null)
    {
        var inner = _inner.GetModels(region, year, make);
        var extra = _entries
            .Where(e => e.Region == region && (year is null || e.Year == year) &&
                        (make is null || string.Equals(e.Make.Trim(), make.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Select(e => e.Model.Trim());
        return Merge(inner.Select(m => m.Name), extra).Select(n => new VehicleModel { Name = n }).ToArray();
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Merge(IEnumerable<string> inner, IEnumerable<string> extra)
    {
        var baseList = inner.ToList();
        var known = new HashSet<string>(baseList, StringComparer.OrdinalIgnoreCase);
        var additions = extra.Where(known.Add).ToList();
        if (additions.Count == 0)
            return baseList;
        baseList.AddRange(additions);
        return baseList.OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
    }
}
