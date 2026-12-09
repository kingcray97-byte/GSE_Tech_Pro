using GseTechPro.App.Services;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>A vehicle picked in the selector is not replaced by a VIN that names no make (or the same make).</summary>
public sealed class VehicleProfileReconcilerTests
{
    private static VehicleProfile Picked() => new()
    {
        Make = "Chevrolet",
        Model = "Silverado 1500",
        Year = 2023,
        Region = VehicleRegion.Domestic,
        Source = VehicleProfileSource.Manual,
    };

    private static VehicleProfile Read(string? make, int? year = null) => new()
    {
        Vin = "FIXTUREVIN0000001",
        Make = make,
        Year = year,
        Protocol = ProtocolType.OBD2,
        Source = VehicleProfileSource.Auto,
    };

    [Fact]
    public void NoPick_UsesRead()
    {
        var read = Read(null);
        Assert.Same(read, VehicleProfileReconciler.Reconcile(null, read, out var note));
        Assert.Null(note);
    }

    [Fact]
    public void PreviousAutoVehicle_UsesRead()
    {
        var read = Read(null);
        var auto = Picked() with { Source = VehicleProfileSource.Auto };
        Assert.Same(read, VehicleProfileReconciler.Reconcile(auto, read, out _));
    }

    [Fact]
    public void VinWithoutMake_KeepsPickAndAddsVinAndProtocol()
    {
        var result = VehicleProfileReconciler.Reconcile(Picked(), Read(null), out var note);

        Assert.Equal("Chevrolet", result.Make);
        Assert.Equal("Silverado 1500", result.Model);
        Assert.Equal(2023, result.Year);
        Assert.Equal("FIXTUREVIN0000001", result.Vin);
        Assert.Equal(ProtocolType.OBD2, result.Protocol);
        Assert.Equal(VehicleProfileSource.Manual, result.Source);
        Assert.Contains("keeping the selected Chevrolet", note);
    }

    [Fact]
    public void VinWithSameMake_UsesVinAndKeepsPickedModel()
    {
        var result = VehicleProfileReconciler.Reconcile(Picked(), Read("chevrolet", year: 2021), out var note);

        Assert.Equal("chevrolet", result.Make);
        Assert.Equal(2021, result.Year); // the VIN's year wins
        Assert.Equal("Silverado 1500", result.Model);
        Assert.Equal(VehicleRegion.Domestic, result.Region);
        Assert.Equal(VehicleProfileSource.Auto, result.Source);
        Assert.Null(note);
    }

    [Fact]
    public void VinWithOtherMake_UsesVin()
    {
        var read = Read("Ford", year: 2020);
        var result = VehicleProfileReconciler.Reconcile(Picked(), read, out var note);

        Assert.Same(read, result);
        Assert.Contains("not the selected Chevrolet", note);
    }
}
