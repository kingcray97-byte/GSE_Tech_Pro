using System.Security.Principal;
using GseTechPro.Devices.Writes;

namespace GseTechPro.Devices.Host32;

/// <summary>
/// The elevated helper for the administrator write policy (ADR-017 §2.1). Setup starts this executable with a UAC
/// prompt; it changes the policy file and exits. It never opens a device or a pipe. Arguments:
/// <see cref="WritePolicyArguments"/>.
/// </summary>
internal static class WritePolicyCommand
{
    private const int Done = 0;
    private const int Failed = 1;
    private const int BadArguments = 2;
    private const int NotAdministrator = 5;

    public static int Run(string[] args)
    {
        var (package, entry, error) = WritePolicyArguments.Parse(args);
        if (error is not null)
        {
            Console.Error.WriteLine(error);
            return BadArguments;
        }

        if (!OperatingSystem.IsWindows())
            return Failed;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            Console.Error.WriteLine("Changing the write policy needs administrator rights.");
            return NotAdministrator;
        }

        try
        {
            if (entry is null)
                DeviceWritePolicyFile.Revoke(package);
            else
                DeviceWritePolicyFile.Allow(entry with { ApprovedBy = identity.Name, ApprovedUtc = DateTimeOffset.UtcNow });
            return Done;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"The write policy was not changed: {ex.Message}");
            return Failed;
        }
    }
}
