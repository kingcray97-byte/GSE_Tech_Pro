using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.App.Services;

/// <summary>
/// Decides which vehicle is active after a VIN is read on connect, when the technician may already have picked
/// one in the vehicle selector.
/// <list type="bullet">
/// <item>No picked vehicle (or the current one came from a VIN): the read vehicle is used.</item>
/// <item>The VIN gives no make (not decodable, simulator VIN): the picked vehicle is kept, with the read VIN and
/// protocol added.</item>
/// <item>The VIN gives the picked make: the read vehicle is used, and the pick fills what the VIN does not give
/// (model, and year, engine or region when the VIN has none).</item>
/// <item>The VIN gives another make: the read vehicle is used. The connected vehicle is the truth.</item>
/// </list>
/// </summary>
public static class VehicleProfileReconciler
{
    /// <summary>Returns the vehicle to make active; <paramref name="note"/> explains a kept or replaced pick.</summary>
    public static VehicleProfile Reconcile(VehicleProfile? current, VehicleProfile read, out string? note)
    {
        ArgumentNullException.ThrowIfNull(read);
        note = null;
        if (current is null || current.Source != VehicleProfileSource.Manual || string.IsNullOrWhiteSpace(current.Make))
            return read;

        var vin = string.IsNullOrWhiteSpace(read.Vin) ? "<none>" : read.Vin;
        if (string.IsNullOrWhiteSpace(read.Make))
        {
            note = $"VIN {vin} does not identify a make; keeping the selected {current.Make}.";
            return current with
            {
                Vin = string.IsNullOrWhiteSpace(read.Vin) ? current.Vin : read.Vin,
                Protocol = read.Protocol ?? current.Protocol,
            };
        }

        if (string.Equals(read.Make.Trim(), current.Make.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return read with
            {
                Model = read.Model ?? current.Model,
                Year = read.Year ?? current.Year,
                Engine = read.Engine ?? current.Engine,
                Region = read.Region ?? current.Region,
            };
        }

        note = $"VIN {vin} identifies a {read.Make}, not the selected {current.Make}; using the VIN.";
        return read;
    }
}
