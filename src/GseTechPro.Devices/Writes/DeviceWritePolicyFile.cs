using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>The policy in force, or why there is none (no policy = no writes).</summary>
public sealed record DeviceWritePolicyState(DeviceWritePolicy? Policy, string Problem);

/// <summary>
/// Reads and changes the administrator policy file (ADR-017 §2.1). The host trusts the file only when its access
/// list shows that nobody but administrators and the system can change it, so a file a normal process created is
/// ignored. <see cref="Allow"/> and <see cref="Revoke"/> run in the elevated helper (the host executable started
/// with a UAC prompt), never in the app.
/// </summary>
public static class DeviceWritePolicyFile
{
    private const string TurnedOff =
        "Resets on real vehicles are turned off for this package. An administrator can allow them in Setup › OEM Packages.";

    [SupportedOSPlatform("windows")]
    private const FileSystemRights ChangeRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership;

    // GENERIC_ALL and GENERIC_WRITE as they can appear in a raw access mask.
    private const int GenericChangeMask = 0x10000000 | 0x40000000;

    public static DeviceWritePolicyState Load(string? path = null, Func<string, string?>? checkProtection = null)
    {
        path ??= DeviceWritePolicy.DefaultPath;
        try
        {
            if (!File.Exists(path))
                return new DeviceWritePolicyState(null, TurnedOff);

            var problem = (checkProtection ?? ProtectionProblem)(path);
            if (problem is not null)
                return new DeviceWritePolicyState(null, problem);

            var policy = JsonSerializer.Deserialize<DeviceWritePolicy>(File.ReadAllText(path), DeviceWritePolicy.Json);
            return policy is { FormatVersion: 1, Packages: not null }
                ? new DeviceWritePolicyState(policy, "")
                : new DeviceWritePolicyState(null, "The write policy file has an unknown format, so it is ignored.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new DeviceWritePolicyState(null, $"The write policy file could not be read, so it is ignored: {ex.Message}");
        }
    }

    /// <summary>Reason shown when a policy exists but does not cover the package.</summary>
    public static string NotAllowedReason => TurnedOff;

    /// <summary>Null when only administrators and the system can change the file; otherwise why it is not trusted.</summary>
    public static string? ProtectionProblem(string path)
    {
        if (!OperatingSystem.IsWindows())
            return "The write policy file can only be checked on Windows.";

        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        return ProtectionProblem(security);
    }

    [SupportedOSPlatform("windows")]
    public static string? ProtectionProblem(FileSecurity security)
    {
        const string untrusted = "The write policy file can be changed without administrator rights, so it is ignored.";
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsAdministrative(owner))
            return untrusted;

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        // A missing access list gives everyone full control and lists no rules.
        if (rules.Count == 0)
            return untrusted;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow || IsAdministrative((SecurityIdentifier)rule.IdentityReference))
                continue;
            if ((rule.FileSystemRights & ChangeRights) != 0 || ((int)rule.FileSystemRights & GenericChangeMask) != 0)
                return untrusted;
        }

        return null;
    }

    /// <summary>Adds or replaces one package's entry. Needs administrator rights.</summary>
    [SupportedOSPlatform("windows")]
    public static void Allow(DeviceWritePolicyEntry entry, string? path = null)
    {
        path ??= DeviceWritePolicy.DefaultPath;
        Save(path, Edit(Load(path).Policy, entry.PackageId, entry));
    }

    /// <summary>Removes one package's entry. Needs administrator rights.</summary>
    [SupportedOSPlatform("windows")]
    public static void Revoke(string packageId, string? path = null)
    {
        path ??= DeviceWritePolicy.DefaultPath;
        if (File.Exists(path))
            Save(path, Edit(Load(path).Policy, packageId, null));
    }

    /// <summary>The policy with the package's entry replaced (or removed when <paramref name="entry"/> is null).</summary>
    public static DeviceWritePolicy Edit(DeviceWritePolicy? current, string packageId, DeviceWritePolicyEntry? entry)
    {
        var packages = (current?.Packages ?? Array.Empty<DeviceWritePolicyEntry>())
            .Where(p => !string.Equals(p.PackageId, packageId, StringComparison.Ordinal)).ToList();
        if (entry is not null)
            packages.Add(entry);
        return new DeviceWritePolicy { Packages = packages };
    }

    [SupportedOSPlatform("windows")]
    private static void Save(string path, DeviceWritePolicy policy)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        directory.Create();
        // A link planted by a normal user could send this elevated write somewhere else.
        for (var d = directory; d?.Parent is not null; d = d.Parent)
        {
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"'{d.FullName}' is a link. The write policy was not changed.");
        }

        directory.SetAccessControl(Protect(new DirectorySecurity(), InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit));
        var temp = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(policy, DeviceWritePolicy.Json));
            new FileInfo(temp).SetAccessControl(Protect(new FileSecurity(), InheritanceFlags.None));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    [SupportedOSPlatform("windows")]
    private static T Protect<T>(T security, InheritanceFlags inheritance) where T : FileSystemSecurity
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsAdministrative(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        // NT SERVICE\TrustedInstaller
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
}
