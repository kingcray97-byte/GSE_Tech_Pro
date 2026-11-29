using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using GseTechPro.App.Services;
using Xunit;

namespace GseTechPro.App.Tests;

/// <summary>
/// The launcher's spawn path: what it starts, that it never starts a second service while its own is
/// still alive, that cleanup never kills its own service, and that the service is tied to the app.
/// A harmless long-running stand-in (<c>ping</c>) takes the place of python; nothing listens on the
/// port, so <c>/health</c> never answers.
/// </summary>
public sealed class AiServiceLauncherSpawnTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gse-ai-launch-" + Guid.NewGuid().ToString("N"));

    public AiServiceLauncherSpawnTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "AiService", "config"));
        File.WriteAllText(Path.Combine(_root, "python.exe"), string.Empty);
        File.WriteAllText(Path.Combine(_root, "AiService", "config", "config.yaml"), "service: {}\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Spawn_PassesModulePortTokenAndConfig_InServiceDirectory()
    {
        ProcessStartInfo? seen = null;
        var launcher = NewLauncher(psi =>
        {
            seen = psi;
            return null; // simulate a failed start
        });

        using var client = NewClient(launcher);
        var ok = await launcher.EnsureServiceRunningAsync(client);

        Assert.False(ok);
        Assert.NotNull(seen);
        Assert.Equal(Path.Combine(_root, "python.exe"), seen!.FileName);
        Assert.Equal(Path.Combine(_root, "AiService"), seen.WorkingDirectory);
        Assert.StartsWith($"-m app.main --port {launcher.Port} --token {launcher.Token}", seen.Arguments);
        Assert.Contains($"--config \"{Path.Combine(_root, "AiService", "config", "config.yaml")}\"", seen.Arguments);
        Assert.True(seen.CreateNoWindow);
        Assert.False(seen.UseShellExecute);
        Assert.DoesNotContain("--oem-index", seen.Arguments); // not set: the service uses its own fallback
    }

    [Fact]
    public async Task Spawn_PassesTheAppsOemIndex_Quoted()
    {
        ProcessStartInfo? seen = null;
        var launcher = NewLauncher(psi =>
        {
            seen = psi;
            return null;
        });
        var index = Path.Combine(_root, "OEM packages", "oem-index.db"); // a space, and the file need not exist yet
        launcher.LaunchOptions.OemIndexPath = index;

        using var client = NewClient(launcher);
        await launcher.EnsureServiceRunningAsync(client);

        Assert.NotNull(seen);
        Assert.Contains($"--oem-index \"{index}\"", seen!.Arguments);
    }

    [Fact]
    public void OemIndexPath_FromThePackageStore_IsTheRootsIndexFile()
    {
        var root = Path.Combine(_root, "oem");
        using var services = OemPackageServices.Bootstrap(
            new OemModuleRegistry(), new GseTechPro.Data.VehicleCatalog(), root);

        Assert.Equal(Path.Combine(Path.GetFullPath(root), "oem-index.db"), services.Store!.Index.DatabasePath);
    }

    [Fact]
    public async Task FailedSpawn_StartsCooldown_SoTheNextPollDoesNotRetryAtOnce()
    {
        var starts = 0;
        var launcher = NewLauncher(_ =>
        {
            starts++;
            return null;
        });
        using var client = NewClient(launcher);

        Assert.False(await launcher.EnsureServiceRunningAsync(client));
        Assert.False(await launcher.EnsureServiceRunningAsync(client));

        Assert.Equal(1, starts);
        Assert.Contains("cooldown", launcher.StatusNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MissingLayout_DoesNotSpawn()
    {
        var starts = 0;
        var options = new AiServiceLaunchOptions
        {
            PythonExecutablePath = Path.Combine(_root, "missing", "python.exe"),
            ServiceWorkingDirectory = Path.Combine(_root, "missing"),
            Enabled = false,
            ProcessStarter = _ => { starts++; return null; },
        };
        var launcher = new AiServiceLauncher(port: FreePort(), token: AiServiceLauncher.GenerateInstallToken(),
            allowDevTokenFallback: false, launchOptions: options, tokenFilePath: Path.Combine(_root, "t.token"));
        using var client = NewClient(launcher);

        Assert.False(await launcher.EnsureServiceRunningAsync(client));
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task OwnServiceStillAlive_IsWaitedFor_NotRespawned_AndIsInTheAppJob()
    {
        var starts = 0;
        Process? standIn = null;
        var launcher = NewLauncher(_ =>
        {
            starts++;
            standIn = StartStandIn();
            return standIn;
        });
        using var client = NewClient(launcher);

        try
        {
            // First poll: starts the stand-in, which never answers /health → times out.
            Assert.False(await launcher.EnsureServiceRunningAsync(client));
            Assert.Equal(1, starts);
            Assert.True(launcher.IsServiceOwnedByApp);
            Assert.False(standIn!.HasExited);
            Assert.True(launcher.IsServiceInAppJob);
            Assert.True(ChildProcessJob.IsAssigned(standIn));

            // Second poll, still inside the failure cooldown: the live service is waited for again,
            // never killed as "stale" and never started twice.
            Assert.False(await launcher.EnsureServiceRunningAsync(client));
            Assert.Equal(1, starts);
            Assert.False(standIn.HasExited);
            Assert.Equal(standIn.Id, launcher.OwnedServicePid);
            Assert.DoesNotContain("cooldown", launcher.StatusNote, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            var pid = standIn?.Id;
            launcher.StopOwnedService();
            Assert.False(launcher.IsServiceOwnedByApp);
            if (pid is int p)
            {
                Assert.True(WaitForExit(p, TimeSpan.FromSeconds(10)), "StopOwnedService should end the service.");
            }
        }
    }

    [Fact]
    public void SelectStalePids_KillsOnlyOtherPythonProcesses()
    {
        var names = new Dictionary<int, string?>
        {
            [10] = "python",       // stale service from a crashed run → kill
            [11] = "python",       // the service this app owns → keep
            [12] = "llama-server", // not python → keep
            [13] = "GseTechPro.App", // this app → keep
            [14] = null,           // already gone → keep
            [15] = "PYTHONW",      // case-insensitive → kill
        };

        var stale = AiServiceLauncher.SelectStalePids(
            new[] { 10, 11, 12, 13, 14, 15, 10, 0, -1 },
            ownedServicePid: 11,
            selfPid: 13,
            processNameOf: pid => names.TryGetValue(pid, out var n) ? n : null);

        Assert.Equal(new[] { 10, 15 }, stale);
    }

    [Fact]
    public void SelectStalePids_WithNoOwnedService_StillSkipsSelf()
    {
        var stale = AiServiceLauncher.SelectStalePids(
            new[] { 5, 6 }, ownedServicePid: null, selfPid: 6, processNameOf: _ => "python");

        Assert.Equal(new[] { 5 }, stale);
    }

    private AiServiceLauncher NewLauncher(Func<ProcessStartInfo, Process?> starter)
    {
        var options = new AiServiceLaunchOptions
        {
            PythonExecutablePath = Path.Combine(_root, "python.exe"),
            ServiceWorkingDirectory = Path.Combine(_root, "AiService"),
            ConfigPath = Path.Combine(_root, "AiService", "config", "config.yaml"),
            LogDirectory = Path.Combine(_root, "logs"),
            Enabled = true,
            StartupTimeout = TimeSpan.FromMilliseconds(600),
            PollInterval = TimeSpan.FromMilliseconds(100),
            ProcessStarter = starter,
        };
        return new AiServiceLauncher(
            port: FreePort(),
            token: AiServiceLauncher.GenerateInstallToken(),
            allowDevTokenFallback: false,
            launchOptions: options,
            tokenFilePath: Path.Combine(_root, "ai-service.token"));
    }

    private static AiServiceClient NewClient(AiServiceLauncher launcher) =>
        new(new HttpClient(), launcher.Token, launcher.BaseUrl);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process StartStandIn() =>
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "PING.EXE"),
            Arguments = "-n 120 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;

    private static bool WaitForExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            return true; // already gone
        }
    }
}
