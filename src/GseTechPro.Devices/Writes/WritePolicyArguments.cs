using System.Text.RegularExpressions;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>
/// Command line of the elevated policy helper (ADR-017 §2.1), shared by the app that starts it and the host
/// executable that runs it.
/// <code>
/// --allow-writes  --package id --version 1.2.3 --sha256 hex --capability reset_services,actuator_test
/// --revoke-writes --package id
/// </code>
/// </summary>
public static partial class WritePolicyArguments
{
    private const string AllowWrites = "--allow-writes";
    private const string RevokeWrites = "--revoke-writes";

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9._-]{0,127}\z")]
    private static partial Regex PackageId();

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex Version();

    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z")]
    private static partial Regex Sha256();

    /// <summary>Allows exactly these capabilities; they replace what the package was allowed before.</summary>
    public static string[] Allow(OemRecordRef package, IEnumerable<string> capabilities) => new[]
    {
        AllowWrites, "--package", package.PackageId, "--version", package.Version,
        "--sha256", package.ManifestSha256, "--capability", string.Join(',', capabilities),
    };

    public static string[] Revoke(string packageId) => new[] { RevokeWrites, "--package", packageId };

    public static bool IsRequested(string[] args) => args.Contains(AllowWrites) || args.Contains(RevokeWrites);

    /// <summary>The entry the arguments ask for (null entry = revoke), or an error text.</summary>
    public static (string PackageId, DeviceWritePolicyEntry? Entry, string? Error) Parse(string[] args)
    {
        string Value(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : "";

        var package = Value("--package");
        if (!PackageId().IsMatch(package))
            return ("", null, "Missing or invalid --package.");
        if (args.Contains(RevokeWrites))
            return args.Contains(AllowWrites) ? ("", null, "Use either --allow-writes or --revoke-writes.") : (package, null, null);

        var capabilities = Value("--capability").Split(',').Distinct(StringComparer.Ordinal).ToArray();
        if (!capabilities.All(c => DeviceWritePolicy.SupportedCapabilities.Contains(c, StringComparer.Ordinal)))
            return ("", null, "Missing or unsupported --capability.");
        if (!Version().IsMatch(Value("--version")) || !Sha256().IsMatch(Value("--sha256")))
            return ("", null, "Missing or invalid --version or --sha256.");
        return (package, new DeviceWritePolicyEntry
        {
            PackageId = package,
            Version = Value("--version"),
            ManifestSha256 = Value("--sha256").ToLowerInvariant(),
            Capabilities = capabilities,
        }, null);
    }
}
