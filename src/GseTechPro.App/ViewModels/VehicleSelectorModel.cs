using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// Vehicle/VCI selection plan, Step 9: the Years / Makes / Models cascade behind the vehicle selector dialog.
/// Pure logic (no WinUI types) so it can be unit tested; <c>VehicleSelectorDialog</c> binds to it.
/// Choosing a year rebuilds Makes (and clears the make/model choice); choosing a make rebuilds Models.
/// </summary>
public sealed class VehicleSelectorModel : ObservableObject
{
    private int _selectedYearIndex = -1;
    private int _selectedMakeIndex = -1;
    private int _selectedModelIndex = -1;
    private bool _initialized;
    private Dictionary<string, List<string>> _yearlessModelsByMake = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _yearlessMakes = new();

    public VehicleSelectorModel(IVehicleCatalog catalog, VehicleRegion region, string? systemName = null)
    {
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Region = region;
        SystemName = systemName;
    }

    public IVehicleCatalog Catalog { get; }

    public VehicleRegion Region { get; }

    /// <summary>HD system name (Engine / Trans / ABS / Truck) or <c>null</c> for a plain vehicle selection.</summary>
    public string? SystemName { get; }

    public string Title => IsControllerOnly ? ControllerCatalog.BuildTitle(SystemName!) : BuildTitle(SystemName);

    /// <summary>
    /// True for Engine / Trans / ABS: the VCI is connected straight to one controller, so the selector lists
    /// component manufacturers and controllers (no year step). Truck and the light-duty regions keep the full
    /// Year / Make / Model cascade.
    /// </summary>
    public bool IsControllerOnly => ControllerCatalog.IsControllerOnly(SystemName);

    /// <summary>Header of the manufacturer list.</summary>
    public string MakesHeader => IsControllerOnly ? "Manufacturers" : "Makes";

    /// <summary>Header of the second list: Models, or Engines / Transmissions / ABS Controllers.</summary>
    public string ModelsHeader => IsControllerOnly ? ControllerCatalog.ControllersHeader(SystemName) : "Models";

    /// <summary>Wiring hint for controller-only connections; empty otherwise.</summary>
    public string ConnectionHint => ControllerCatalog.ConnectionHint(SystemName);

    /// <summary>Real model years, newest first (no "year not specified" entry; see <see cref="YearItems"/>).</summary>
    public ObservableCollection<int> Years { get; } = new();

    /// <summary>
    /// What the Years tab shows: every year in <see cref="Years"/> followed, only when the region's catalog has
    /// year-less (component / equipment) entries, by <see cref="YearNotSpecifiedText"/>. Indexes below
    /// <c>Years.Count</c> are identical in both collections.
    /// </summary>
    public ObservableCollection<string> YearItems { get; } = new();

    /// <summary>Label of the explicit year-less choice. We never invent a model year for component entries.</summary>
    public const string YearNotSpecifiedText = "Year not specified";

    /// <summary>True when the region has year-less entries and <see cref="YearItems"/> ends with the year-less choice.</summary>
    public bool HasYearNotSpecifiedOption => _yearlessMakes.Count > 0;

    /// <summary>True when the "Year not specified" entry is the selected one.</summary>
    public bool IsYearNotSpecifiedSelected =>
        HasYearNotSpecifiedOption && _selectedYearIndex == Years.Count && _selectedYearIndex >= 0;

    public ObservableCollection<string> Makes { get; } = new();

    public ObservableCollection<string> Models { get; } = new();

    /// <summary>The dialog title: names the system for HD selections, otherwise "Select Vehicle".</summary>
    public static string BuildTitle(string? systemName) =>
        systemName is not null ? $"Select Vehicle for {systemName} Diagnostics" : "Select Vehicle";

    /// <summary>Selected index in <see cref="Years"/>; -1 = none. Changing it rebuilds Makes and clears make/model.</summary>
    public int SelectedYearIndex
    {
        get => _selectedYearIndex;
        set
        {
            value = Normalize(value, YearItems.Count);
            if (!SetProperty(ref _selectedYearIndex, value))
                return;

            // Reset downstream choices first so a ListView writing -1 while the lists are rebuilt is a no-op.
            _selectedMakeIndex = -1;
            _selectedModelIndex = -1;
            Makes.Clear();
            Models.Clear();

            if (SelectedYear is int year)
            {
                foreach (var make in Catalog.GetMakes(Region, year))
                    Makes.Add(make.Name);
            }
            else if (IsYearNotSpecifiedSelected)
            {
                foreach (var make in _yearlessMakes)
                    Makes.Add(make);
            }

            OnPropertyChanged(nameof(SelectedMakeIndex));
            OnPropertyChanged(nameof(SelectedModelIndex));
            RaiseSelectionChanged();
        }
    }

    /// <summary>Selected index in <see cref="Makes"/>; -1 = none. Changing it rebuilds Models and clears the model.</summary>
    public int SelectedMakeIndex
    {
        get => _selectedMakeIndex;
        set
        {
            value = Normalize(value, Makes.Count);
            if (!SetProperty(ref _selectedMakeIndex, value))
                return;

            _selectedModelIndex = -1;
            Models.Clear();

            if (SelectedMake is string make)
            {
                if (IsControllerOnly)
                {
                    foreach (var controller in ControllersFor(make))
                        Models.Add(controller);
                }
                else if (SelectedYear is int year)
                {
                    foreach (var model in Catalog.GetModels(Region, year, make))
                        Models.Add(model.Name);
                }
                else if (IsYearNotSpecifiedSelected && _yearlessModelsByMake.TryGetValue(make, out var yearless))
                {
                    foreach (var model in yearless)
                        Models.Add(model);
                }
            }

            OnPropertyChanged(nameof(SelectedModelIndex));
            RaiseSelectionChanged();
        }
    }

    /// <summary>Selected index in <see cref="Models"/>; -1 = none.</summary>
    public int SelectedModelIndex
    {
        get => _selectedModelIndex;
        set
        {
            value = Normalize(value, Models.Count);
            if (!SetProperty(ref _selectedModelIndex, value))
                return;

            RaiseSelectionChanged();
        }
    }

    public int? SelectedYear => InRange(_selectedYearIndex, Years.Count) ? Years[_selectedYearIndex] : null;

    public string? SelectedMake => InRange(_selectedMakeIndex, Makes.Count) ? Makes[_selectedMakeIndex] : null;

    public string? SelectedModel => InRange(_selectedModelIndex, Models.Count) ? Models[_selectedModelIndex] : null;

    /// <summary>True when a year (or "Year not specified"), a make and a model are all chosen.</summary>
    public bool IsSaveEnabled => (IsControllerOnly || _selectedYearIndex >= 0) && _selectedMakeIndex >= 0 && _selectedModelIndex >= 0;

    /// <summary>One-line "2024 › Ford › F-150" summary of the current choice for the dialog footer.</summary>
    public string SelectionSummary
    {
        get
        {
            var parts = new List<string>();
            if (IsControllerOnly)
            {
                if (SelectedMake is string m) parts.Add(m);
                if (SelectedModel is string c) parts.Add(c);
                return parts.Count == 0
                    ? "Choose a manufacturer, then a controller."
                    : "Controller only › " + string.Join(" › ", parts);
            }

            if (SelectedYear is int y) parts.Add(y.ToString());
            else if (IsYearNotSpecifiedSelected) parts.Add(YearNotSpecifiedText);
            if (SelectedMake is string make) parts.Add(make);
            if (SelectedModel is string model) parts.Add(model);
            return parts.Count == 0 ? "Choose a year, make and model." : string.Join(" › ", parts);
        }
    }

    /// <summary>Loads the catalog and fills <see cref="Years"/> newest first. Safe to call more than once.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
            return;

        await Catalog.LoadAsync(cancellationToken);

        var years = Catalog.GetYears().Select(y => y.Year).Distinct().OrderByDescending(y => y).ToList();

        // Finding the year-less entries walks the (in-memory) catalog once per year; keep it off the UI thread.
        var yearless = await Task.Run(() => FindYearlessEntries(years), cancellationToken);
        _yearlessMakes = yearless.Makes;
        _yearlessModelsByMake = yearless.ModelsByMake;

        Years.Clear();
        YearItems.Clear();

        if (IsControllerOnly)
        {
            // No year step: list this system's manufacturers straight away.
            Makes.Clear();
            foreach (var manufacturer in ControllerCatalog.GetManufacturers(SystemName))
                Makes.Add(manufacturer.Name);
            _initialized = true;
            return;
        }

        foreach (var year in years)
        {
            Years.Add(year);
            YearItems.Add(year.ToString());
        }

        if (HasYearNotSpecifiedOption)
            YearItems.Add(YearNotSpecifiedText);

        OnPropertyChanged(nameof(HasYearNotSpecifiedOption));

        _initialized = true;
    }

    /// <summary>Builds the manual profile for the current choice, or <c>null</c> when the choice is incomplete.</summary>
    public VehicleProfile? BuildProfile()
    {
        if (!IsSaveEnabled)
            return null;

        if (IsControllerOnly)
        {
            var controller = SelectedModel == ControllerCatalog.OtherControllerText ? GenericControllerText : SelectedModel;
            return new VehicleProfile
            {
                Vin = null,
                Make = SelectedMake,
                Model = controller,
                Year = null, // a controller-only connection has no vehicle model year
                Engine = SystemName == ControllerCatalog.EngineSystem ? $"{SelectedMake} {controller}" : null,
                Region = Region,
                Source = VehicleProfileSource.Manual,
                Protocol = null,
            };
        }

        // A concrete year, or null for the explicit "Year not specified" choice (component entries have no year).
        int? year = SelectedYear;
        if (year is null && !IsYearNotSpecifiedSelected)
            return null;

        return new VehicleProfile
        {
            Vin = null,
            Make = SelectedMake,
            Model = SelectedModel,
            Year = year,
            Region = Region,
            Source = VehicleProfileSource.Manual,
            Protocol = null,
        };
    }

    /// <summary>
    /// Makes and models of the current region that exist in the catalog only without a model year: present in an
    /// unfiltered query (<c>year = null</c> means "all") but in no year-filtered query. Seeded makes with years
    /// therefore never show up here, so the seeded flow is unchanged.
    /// </summary>
    private (List<string> Makes, Dictionary<string, List<string>> ModelsByMake) FindYearlessEntries(IReadOnlyList<int> years)
    {
        var makes = new List<string>();
        var modelsByMake = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var makesByYear = years.ToDictionary(y => y, y => new HashSet<string>(
            Catalog.GetMakes(Region, y).Select(m => m.Name), StringComparer.OrdinalIgnoreCase));

        foreach (var make in Catalog.GetMakes(Region, null).Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var withYear = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var year in years)
            {
                if (makesByYear[year].Contains(make))
                    withYear.UnionWith(Catalog.GetModels(Region, year, make).Select(m => m.Name));
            }

            var models = Catalog.GetModels(Region, null, make).Select(m => m.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !withYear.Contains(n)).ToList();
            if (models.Count == 0)
                continue;

            makes.Add(make);
            modelsByMake[make] = models;
        }

        return (makes, modelsByMake);
    }

    /// <summary>Model saved for the "Other / not listed" choice: generic diagnostics for that manufacturer.</summary>
    public const string GenericControllerText = "Generic controller";

    /// <summary>
    /// Controllers of <paramref name="manufacturer"/>: entries from installed OEM packages first (they carry
    /// OEM data, e.g. Allison Gen 3), then the built-in list, then <see cref="ControllerCatalog.OtherControllerText"/>.
    /// </summary>
    private IEnumerable<string> ControllersFor(string manufacturer)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_yearlessModelsByMake.TryGetValue(manufacturer, out var packaged))
        {
            foreach (var name in packaged)
                if (seen.Add(name)) yield return name;
        }

        var builtIn = ControllerCatalog.GetManufacturers(SystemName)
            .FirstOrDefault(m => string.Equals(m.Name, manufacturer, StringComparison.OrdinalIgnoreCase));
        if (builtIn is not null)
        {
            foreach (var name in builtIn.Controllers)
                if (seen.Add(name)) yield return name;
        }

        yield return ControllerCatalog.OtherControllerText;
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(IsSaveEnabled));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private static bool InRange(int index, int count) => index >= 0 && index < count;

    private static int Normalize(int index, int count) => InRange(index, count) ? index : -1;
}

