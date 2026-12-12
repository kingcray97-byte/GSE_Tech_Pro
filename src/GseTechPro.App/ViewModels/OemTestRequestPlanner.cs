using System.Globalization;
using GseTechPro.Core.Contracts;

namespace GseTechPro.App.ViewModels;

/// <summary>
/// What starting (and stopping) one Onboard Test row would send. <see cref="CanStart"/> is false, with the
/// reason in <see cref="Reason"/>, when the package lacks something the request needs; nothing is guessed.
/// </summary>
public sealed record OemTestPlan
{
    public bool CanStart { get; init; }

    /// <summary>Why the test cannot start, or a one-line description of what Start sends.</summary>
    public string Reason { get; init; } = "";

    /// <summary>UDS request that starts the test.</summary>
    public byte[] Start { get; init; } = Array.Empty<byte>();

    /// <summary>UDS request that ends it (return control / stop routine), or null when there is none.</summary>
    public byte[]? Stop { get; init; }

    /// <summary>Diagnostic session to enter first ($10), or null.</summary>
    public byte? Session { get; init; }

    /// <summary>Capability the package must declare (safety gate input).</summary>
    public string? RequiredCapability { get; init; }

    public static OemTestPlan No(string reason) => new() { Reason = reason };
}

/// <summary>
/// Builds the UDS requests for an Onboard Test row from the OEM package data only (AGENTS.md rule 5): a test
/// with no DID / routine id / reset type, a parameter without a value, or a security-access requirement is
/// reported as not startable instead of being filled in.
/// </summary>
public static class OemTestRequestPlanner
{
    public const string MissingDataHint =
        " Fill it in the package (for example from a SavvyCAN capture) to run this test.";

    public static OemTestPlan Plan(OnboardTestRow row)
    {
        // ADR-017 §6: emissions-related records are documentation only. Older packages have no emissions_related
        // flag; the packager stated it in the description.
        var description = row.Actuator?.Description ?? row.Reset?.Description;
        if (row.Reset?.EmissionsRelated == true ||
            description is not null && description.Contains("emissions-related", StringComparison.OrdinalIgnoreCase))
            return OemTestPlan.No("Emissions-related (aftertreatment/EGR): documentation only, never run (ADR-017 section 6).");

        if (row.Actuator is { } actuator)
            return PlanActuator(actuator);
        if (row.Reset is { } reset)
            return PlanReset(reset);
        return OemTestPlan.No("This entry has no test data.");
    }

    private static OemTestPlan PlanActuator(OemActuatorTest test)
    {
        if (test.RequiresSecurityAccess == true)
            return SecurityRefusal();

        var session = SessionByte(test.Session);
        switch (test.Method)
        {
            case "io_control":
            {
                if (test.Did is not { } did)
                    return OemTestPlan.No("No DID recorded for this test." + MissingDataHint);

                var option = test.ControlOptions.Select(IoControlOption).FirstOrDefault(o => o is not null);
                if (option is not { } opt)
                    return OemTestPlan.No("No I/O control option recorded for this test." + MissingDataHint);

                var state = Array.Empty<byte>();
                if (opt == 0x03)
                {
                    var encoded = EncodeParameters(test.Parameters, out var problem);
                    if (encoded is null)
                        return OemTestPlan.No(problem!);
                    state = encoded;
                }

                var start = new byte[] { UdsServices.InputOutputControlByIdentifier, Hi(did), Lo(did), opt }.Concat(state).ToArray();
                var stop = opt == 0x00
                    ? null
                    : new byte[] { UdsServices.InputOutputControlByIdentifier, Hi(did), Lo(did), 0x00 };
                return new OemTestPlan
                {
                    CanStart = true,
                    Start = start,
                    Stop = stop,
                    Session = session,
                    RequiredCapability = test.RequiredCapability,
                    Reason = $"Start sends I/O control $2F for DID ${did:X4} ({OptionName(opt)}). Stop returns control to the module.",
                };
            }

            case "routine":
            {
                if (test.RoutineId is not { } rid)
                    return OemTestPlan.No("No routine id recorded for this test." + MissingDataHint);

                var options = EncodeParameters(test.Parameters, out var problem);
                if (options is null)
                    return OemTestPlan.No(problem!);

                return new OemTestPlan
                {
                    CanStart = true,
                    Start = new byte[] { UdsServices.RoutineControl, 0x01, Hi(rid), Lo(rid) }.Concat(options).ToArray(),
                    Stop = new byte[] { UdsServices.RoutineControl, 0x02, Hi(rid), Lo(rid) },
                    Session = session,
                    RequiredCapability = test.RequiredCapability,
                    Reason = $"Start sends routine control $31 (start) for routine ${rid:X4}. Stop sends stop routine.",
                };
            }

            default:
                return OemTestPlan.No($"Unknown test method '{test.Method}'.");
        }
    }

    private static OemTestPlan PlanReset(OemResetService reset)
    {
        if (reset.RequiresSecurityAccess == true)
            return SecurityRefusal();

        var session = SessionByte(reset.Session);
        return reset.Method switch
        {
            "ecu_reset" when reset.ResetType is { } type and >= 0 and <= 0xFF => new OemTestPlan
            {
                CanStart = true,
                Start = new[] { UdsServices.EcuReset, (byte)type },
                Session = session,
                RequiredCapability = reset.RequiredCapability,
                Reason = $"Start sends ECU reset $11 (type ${type:X2}).",
            },
            "ecu_reset" => OemTestPlan.No("No reset type recorded for this reset." + MissingDataHint),

            "routine" when reset.RoutineId is { } rid => new OemTestPlan
            {
                CanStart = true,
                Start = new byte[] { UdsServices.RoutineControl, 0x01, Hi(rid), Lo(rid) },
                Session = session,
                RequiredCapability = reset.RequiredCapability,
                Reason = $"Start sends routine control $31 (start) for routine ${rid:X4}.",
            },
            "routine" => OemTestPlan.No("No routine id recorded for this reset." + MissingDataHint),

            "did_write" when reset.Did is { } did && TryParseHex(reset.DataHex, out var data) && data.Length > 0 => new OemTestPlan
            {
                CanStart = true,
                Start = new byte[] { UdsServices.WriteDataByIdentifier, Hi(did), Lo(did) }.Concat(data).ToArray(),
                Session = session,
                RequiredCapability = reset.RequiredCapability,
                Reason = $"Start sends write data $2E to DID ${did:X4} ({Convert.ToHexString(data)}).",
            },
            "did_write" => OemTestPlan.No("No DID or data to write recorded for this reset." + MissingDataHint),

            "procedure" => OemTestPlan.No("Manual procedure: follow the steps in the manufacturer's manual. Nothing is sent to the module."),
            _ => OemTestPlan.No($"Unknown reset method '{reset.Method}'."),
        };
    }

    private static OemTestPlan SecurityRefusal() =>
        OemTestPlan.No("Needs security access (service $27). The app cannot unlock modules yet, so this test cannot start.");

    private static byte? SessionByte(int? session) =>
        session is { } s and >= 1 and <= 0xFF ? (byte)s : null;

    private static byte? IoControlOption(string option) => option switch
    {
        "return_control_to_ecu" => 0x00,
        "reset_to_default" => 0x01,
        "freeze_current_state" => 0x02,
        "short_term_adjustment" => 0x03,
        _ => null,
    };

    private static string OptionName(byte option) => option switch
    {
        0x00 => "return control to module",
        0x01 => "reset to default",
        0x02 => "freeze current state",
        _ => "short-term adjustment",
    };

    /// <summary>Encodes parameters from their package defaults (big-endian); null with a reason when one has no usable value.</summary>
    public static byte[]? EncodeParameters(IReadOnlyList<OemServiceParameter> parameters, out string? problem)
    {
        problem = null;
        var bytes = new List<byte>();
        foreach (var p in parameters)
        {
            if (string.IsNullOrWhiteSpace(p.Default))
            {
                problem = $"Needs a value for '{p.Name}', and the package gives no default. Entering values is not supported yet.";
                return null;
            }

            var text = p.Default.Trim();
            switch (p.Type)
            {
                case "byte" or "enum" when TryParseNumber(text, out var v) && v <= 0xFF:
                    bytes.Add((byte)v);
                    break;
                case "uint16" when TryParseNumber(text, out var v) && v <= 0xFFFF:
                    bytes.Add((byte)(v >> 8));
                    bytes.Add((byte)v);
                    break;
                case "uint32" when TryParseNumber(text, out var v):
                    bytes.Add((byte)(v >> 24));
                    bytes.Add((byte)(v >> 16));
                    bytes.Add((byte)(v >> 8));
                    bytes.Add((byte)v);
                    break;
                case "bytes" when TryParseHex(text, out var raw):
                    bytes.AddRange(raw);
                    break;
                default:
                    problem = $"Cannot encode '{p.Name}' ({p.Type}) from '{text}'.";
                    return null;
            }
        }

        return bytes.ToArray();
    }

    private static bool TryParseNumber(string text, out uint value) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static bool TryParseHex(string? text, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var clean = text.Replace(" ", "").Replace("-", "");
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            clean = clean[2..];
        try
        {
            bytes = Convert.FromHexString(clean);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte Hi(int value) => (byte)(value >> 8);
    private static byte Lo(int value) => (byte)value;
}
