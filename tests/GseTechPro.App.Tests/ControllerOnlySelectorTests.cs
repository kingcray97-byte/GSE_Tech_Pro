using GseTechPro.App.ViewModels;
using GseTechPro.Core.Abstractions;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// HD Engine / Trans / ABS open a controller-only selector: component manufacturers and controllers, no year.
/// Truck keeps the vehicle Year / Make / Model cascade.
/// </summary>
public sealed class ControllerOnlySelectorTests
{
    /// <summary>One truck year plus year-less Allison package entries (as an installed OEM package adds them).</summary>
    private sealed class Catalog : IVehicleCatalog
    {
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<VehicleYear> GetYears() => new[] { new VehicleYear { Year = 2024 } };

        public IReadOnlyList<VehicleMake> GetMakes(VehicleRegion region, int? year = null) =>
            (year is null ? new[] { "Allison", "Freightliner" } : new[] { "Freightliner" })
            .Select(n => new VehicleMake { Name = n }).ToList();

        public IReadOnlyList<VehicleModel> GetModels(VehicleRegion region, int? year = null, string? make = null)
        {
            var names = make switch
            {
                "Allison" when year is null => new[] { "Gen 3", "Gen 4 1K/2K" },
                "Freightliner" => new[] { "Cascadia" },
                _ => Array.Empty<string>(),
            };
            return names.Select(n => new VehicleModel { Name = n }).ToList();
        }
    }

    private static async Task<VehicleSelectorModel> OpenAsync(string system)
    {
        var model = new VehicleSelectorModel(new Catalog(), VehicleRegion.HeavyDuty, system);
        await model.InitializeAsync();
        return model;
    }

    [Theory]
    [InlineData("Engine", new[] { "Cummins", "PACCAR", "Volvo / Mack", "International", "Isuzu & Hino" })]
    [InlineData("Trans", new[] { "Allison", "Eaton", "Dana", "ZF Friedrichshafen" })]
    [InlineData("ABS", new[] { "Bendix", "ZF WABCO", "Meritor", "Haldex", "Denso & Advics", "Continental" })]
    public async Task SystemLists_ItsOwnManufacturers_WithoutAYearStep(string system, string[] expected)
    {
        var model = await OpenAsync(system);

        Assert.True(model.IsControllerOnly);
        Assert.Empty(model.YearItems);
        foreach (var name in expected)
            Assert.Contains(name, model.Makes);
        Assert.DoesNotContain("Freightliner", model.Makes);
        Assert.Equal("Manufacturers", model.MakesHeader);
        Assert.NotEmpty(model.ConnectionHint);
    }

    [Fact]
    public async Task Systems_DoNotShareManufacturers()
    {
        var engine = await OpenAsync("Engine");
        var abs = await OpenAsync("ABS");
        Assert.DoesNotContain("Bendix", engine.Makes);
        Assert.DoesNotContain("Cummins", abs.Makes);
    }

    [Fact]
    public async Task Abs_HintSaysConnectDirectlyToTheAbsController()
    {
        var model = await OpenAsync("ABS");
        Assert.Contains("directly to the ABS controller", model.ConnectionHint);
        Assert.Equal("Connect to ABS Controller", model.Title);
        Assert.Equal("ABS Controllers", model.ModelsHeader);
    }

    [Fact]
    public async Task Trans_Allison_ListsPackageEntriesFirst_ThenBuiltIn_ThenOther()
    {
        var model = await OpenAsync("Trans");
        model.SelectedMakeIndex = model.Makes.IndexOf("Allison");

        Assert.Equal("Gen 3", model.Models[0]);
        Assert.Equal("Gen 4 1K/2K", model.Models[1]);
        Assert.Contains("3000/4000 Series", model.Models);
        Assert.Equal(ControllerCatalog.OtherControllerText, model.Models[^1]);
    }

    [Fact]
    public async Task Save_NeedsManufacturerAndController_AndProfileHasNoYear()
    {
        var model = await OpenAsync("Trans");
        Assert.False(model.IsSaveEnabled);

        model.SelectedMakeIndex = model.Makes.IndexOf("Allison");
        Assert.False(model.IsSaveEnabled);
        model.SelectedModelIndex = model.Models.IndexOf("Gen 3");

        Assert.True(model.IsSaveEnabled);
        Assert.Equal("Controller only › Allison › Gen 3", model.SelectionSummary);
        var profile = model.BuildProfile()!;
        Assert.Null(profile.Year);
        Assert.Equal("Allison", profile.Make);
        Assert.Equal("Gen 3", profile.Model);
        Assert.Equal(VehicleRegion.HeavyDuty, profile.Region);
        Assert.Equal(VehicleProfileSource.Manual, profile.Source);
    }

    [Fact]
    public async Task Engine_Profile_CarriesEngine_AndOtherSavesAsGenericController()
    {
        var model = await OpenAsync("Engine");
        model.SelectedMakeIndex = model.Makes.IndexOf("Cummins");
        model.SelectedModelIndex = model.Models.IndexOf("X15");
        Assert.Equal("Cummins X15", model.BuildProfile()!.Engine);

        model.SelectedModelIndex = model.Models.Count - 1;
        var other = model.BuildProfile()!;
        Assert.Equal(VehicleSelectorModel.GenericControllerText, other.Model);
    }

    [Fact]
    public async Task Truck_KeepsTheVehicleCascade()
    {
        var model = new VehicleSelectorModel(new Catalog(), VehicleRegion.HeavyDuty, "Truck");
        await model.InitializeAsync();

        Assert.False(model.IsControllerOnly);
        Assert.Equal("Select Vehicle for Truck Diagnostics", model.Title);
        Assert.Contains("2024", model.YearItems);
        Assert.Equal("Makes", model.MakesHeader);
        Assert.Equal("", model.ConnectionHint);
    }
}
