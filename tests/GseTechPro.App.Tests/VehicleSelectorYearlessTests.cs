using GseTechPro.App.ViewModels;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using GseTechPro.Data;
using GseTechPro.Devices;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// The selector's explicit "Year not specified" choice for year-less (component / equipment) catalog entries.
/// Year-less entries appear in an unfiltered catalog query (<c>year = null</c>) but in no year-filtered query.
/// </summary>
public sealed class VehicleSelectorYearlessTests
{
    /// <summary>
    /// Heavy duty: 2023/2024 with Freightliner (Cascadia, M2) in both years, plus year-less Allison (Gen 3, Gen 4)
    /// and a year-less model "Glider" of Freightliner (mixed make). Domestic has years only.
    /// </summary>
    private sealed class YearlessCatalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<VehicleYear> GetYears() =>
            new[] { new VehicleYear { Year = 2023 }, new VehicleYear { Year = 2024 } };

        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null)
        {
            if (region == VehicleRegion.Domestic)
                return year is null or 2023 or 2024 ? new[] { new VehicleMake { Name = "Ford" } } : Array.Empty<VehicleMake>();
            if (region != VehicleRegion.HeavyDuty)
                return Array.Empty<VehicleMake>();

            var names = year is null ? new[] { "Allison", "Freightliner" } : new[] { "Freightliner" };
            return names.Select(n => new VehicleMake { Name = n }).ToList();
        }

        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null)
        {
            string[] names;
            if (region == VehicleRegion.Domestic && make == "Ford")
                names = new[] { "F-150" };
            else if (region == VehicleRegion.HeavyDuty && make == "Allison")
                names = year is null ? new[] { "Gen 3", "Gen 4 1K/2K" } : Array.Empty<string>();
            else if (region == VehicleRegion.HeavyDuty && make == "Freightliner")
                names = year is null ? new[] { "Cascadia", "M2", "Glider" } : new[] { "Cascadia", "M2" };
            else
                names = Array.Empty<string>();
            return names.Select(n => new VehicleModel { Name = n }).ToList();
        }
    }

    [Fact]
    public async Task YearlessOption_AppearsOnlyWhenRegionHasYearlessEntries()
    {
        var heavy = new VehicleSelectorModel(new YearlessCatalog(), VehicleRegion.HeavyDuty);
        await heavy.InitializeAsync();
        Assert.True(heavy.HasYearNotSpecifiedOption);
        Assert.Equal(new[] { 2024, 2023 }, heavy.Years);
        Assert.Equal(new[] { "2024", "2023", "Year not specified" }, heavy.YearItems);

        var domestic = new VehicleSelectorModel(new YearlessCatalog(), VehicleRegion.Domestic);
        await domestic.InitializeAsync();
        Assert.False(domestic.HasYearNotSpecifiedOption);
        Assert.Equal(new[] { "2024", "2023" }, domestic.YearItems);
    }

    [Fact]
    public async Task SelectingYearNotSpecified_ListsOnlyYearlessMakesAndModels()
    {
        var model = new VehicleSelectorModel(new YearlessCatalog(), VehicleRegion.HeavyDuty);
        await model.InitializeAsync();

        model.SelectedYearIndex = 2;

        Assert.True(model.IsYearNotSpecifiedSelected);
        Assert.Null(model.SelectedYear);
        Assert.Equal(new[] { "Allison", "Freightliner" }, model.Makes);
        Assert.False(model.IsSaveEnabled);

        model.SelectedMakeIndex = 0; // Allison
        Assert.Equal(new[] { "Gen 3", "Gen 4 1K/2K" }, model.Models);
        Assert.False(model.IsSaveEnabled);

        model.SelectedMakeIndex = 1; // Freightliner: only the model that has no year
        Assert.Equal(new[] { "Glider" }, model.Models);
    }

    [Fact]
    public async Task YearNotSpecified_SaveEnabled_AndBuildProfileHasNullYear()
    {
        var model = new VehicleSelectorModel(new YearlessCatalog(), VehicleRegion.HeavyDuty, "Truck");
        await model.InitializeAsync();
        model.SelectedYearIndex = model.YearItems.Count - 1;
        model.SelectedMakeIndex = 0;
        Assert.Null(model.BuildProfile());
        model.SelectedModelIndex = 0;

        Assert.True(model.IsSaveEnabled);
        Assert.Equal("Year not specified › Allison › Gen 3", model.SelectionSummary);
        var profile = model.BuildProfile();
        Assert.NotNull(profile);
        Assert.Null(profile!.Year);
        Assert.Equal("Allison", profile.Make);
        Assert.Equal("Gen 3", profile.Model);
        Assert.Equal(VehicleRegion.HeavyDuty, profile.Region);
        Assert.Equal(VehicleProfileSource.Manual, profile.Source);
        Assert.Null(profile.Vin);
        Assert.Null(profile.Engine);
        Assert.Null(profile.Protocol);
    }

    [Fact]
    public async Task SeededYearFlow_IsUnchanged_WhenYearlessOptionIsPresent()
    {
        var model = new VehicleSelectorModel(new YearlessCatalog(), VehicleRegion.HeavyDuty);
        await model.InitializeAsync();

        model.SelectedYearIndex = 0; // 2024
        Assert.False(model.IsYearNotSpecifiedSelected);
        Assert.Equal(2024, model.SelectedYear);
        Assert.Equal(new[] { "Freightliner" }, model.Makes);
        model.SelectedMakeIndex = 0;
        Assert.Equal(new[] { "Cascadia", "M2" }, model.Models);
        model.SelectedModelIndex = 1;

        var profile = model.BuildProfile();
        Assert.Equal(2024, profile!.Year);
        Assert.Equal("M2", profile.Model);

        // Switching back and forth resets downstream choices.
        model.SelectedYearIndex = 2;
        Assert.False(model.IsSaveEnabled);
        model.SelectedYearIndex = 1;
        Assert.Equal(new[] { "Freightliner" }, model.Makes);
        Assert.Equal(-1, model.SelectedMakeIndex);
    }

    [Fact]
    public async Task RealSeedCatalog_YearsFlowUnchanged_AndAnyYearlessOptionIsLastAndEmptyBeforeSelection()
    {
        foreach (var region in new[] { VehicleRegion.Domestic, VehicleRegion.Asian, VehicleRegion.European, VehicleRegion.HeavyDuty })
        {
            var model = new VehicleSelectorModel(new VehicleCatalog(), region);
            await model.InitializeAsync();

            Assert.NotEmpty(model.Years);
            Assert.Equal(model.Years.Select(y => y.ToString()), model.YearItems.Take(model.Years.Count));
            Assert.Equal(model.Years.Count + (model.HasYearNotSpecifiedOption ? 1 : 0), model.YearItems.Count);
            Assert.Empty(model.Makes);

            if (model.HasYearNotSpecifiedOption)
            {
                // Seeded GSE equipment has no asserted year (data/vehicles/README.md): reachable only here.
                model.SelectedYearIndex = model.YearItems.Count - 1;
                Assert.NotEmpty(model.Makes);
                model.SelectedMakeIndex = 0;
                Assert.NotEmpty(model.Models);
                model.SelectedModelIndex = 0;
                Assert.Null(model.BuildProfile()!.Year);
            }
        }
    }

    [Fact]
    public async Task Shell_YearlessProfile_ShowsMakeAndModelWithoutUnknownYearArtefacts()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"gse-vehsel-yl-{Guid.NewGuid():N}.db");
        var data = new DataServices(new DatabaseOptions { DatabasePath = dbPath });
        await data.InitializeAsync();
        await using var vm = new MainShellViewModel(data, new DiagnosticAdapterFactory(), vehicleCatalog: new YearlessCatalog());
        vm.VehicleSelectorPresenter = async (catalog, region, system, _) =>
        {
            var m = new VehicleSelectorModel(catalog, region, system);
            await m.InitializeAsync();
            m.SelectedYearIndex = m.YearItems.Count - 1;
            m.SelectedMakeIndex = m.Makes.IndexOf("Allison");
            m.SelectedModelIndex = m.Models.IndexOf("Gen 3");
            return m.BuildProfile();
        };

        await vm.OpenVehicleSelectorAsync(VehicleRegion.HeavyDuty, "Trans");

        Assert.NotNull(vm.ActiveVehicle);
        Assert.Null(vm.ActiveVehicle!.Year);
        Assert.StartsWith("Vehicle selected: Allison Gen 3", vm.StatusBannerMessage);
        Assert.DoesNotContain("(Unknown)", vm.StatusBannerMessage);
        Assert.DoesNotContain("(0)", vm.StatusBannerMessage);
        Assert.Contains("Make: Allison", vm.ActiveVehicleHeaderLine);
        Assert.Contains("Model: Gen 3", vm.ActiveVehicleHeaderLine);
        Assert.DoesNotContain("Year: 0", vm.ActiveVehicleHeaderLine);
    }
}
