using System.Diagnostics;
using System.Security.Cryptography;
using GseTechPro.Core.Contracts;
using GseTechPro.Devices.Ipc;

namespace GseTechPro.Devices;

/// <summary>
/// Owns the lifecycle of the 32-bit device host process: generates the per-session pipe name and
/// per-launch token (ARCHITECTURE.md §1.1.1), locates <c>GseTechPro.Devices.Host32.exe</c>, launches
/// it with <c>--pipe</c>/<c>--token</c>, and tears it down on dispose.
/// </summary>
public sealed class HostProcess : IAsyncDisposable, IDisposable
{
    private const string HostExecutableName = "GseTechPro.Devices.Host32.exe";

    private readonly object _gate = new();
    private Process? _process;

    private HostProcess(string pipeName, string token)
    {
        PipeName = pipeName;
        Token = token;
    }

    public string PipeName { get; }

    public string Token { get; }

    /// <summary>True once the launched host process has exited (or was never started).</summary>
    public bool HasExited => _process?.HasExited ?? true;

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the host process to exit; returns true if it
    /// exited within the window (e.g. because the required x86 .NET runtime is not installed).
    /// </summary>
    public bool WaitForExit(int timeoutMs) => _process?.WaitForExit(timeoutMs) ?? true;

    /// <summary>Generates the app-owned session identity: <c>prefix + "-" + 32 hex</c> name and a 64-hex token.</summary>
    public static (string PipeName, string Token) GenerateSessionIdentity()
    {
        var pipeName = $"{HostProtocol.PipeNamePrefix}-{Guid.NewGuid():N}";
        var tokenBytes = RandomNumberGenerator.GetBytes(HostProtocol.TokenBytes);
        var token = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        return (pipeName, token);
    }

    /// <summary>Locates the host executable next to the app, or under a <c>host32\</c> subfolder.</summary>
    public static string FindHostExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, HostExecutableName);
        if (File.Exists(direct))
            return direct;

        var subdir = Path.Combine(baseDir, "host32", HostExecutableName);
        if (File.Exists(subdir))
            return subdir;

        throw new FileNotFoundException(
            $"Device host executable '{HostExecutableName}' was not found next to the app or under 'host32'.",
            HostExecutableName);
    }

    /// <summary>Generates an identity and launches the host process with it.</summary>
    public static HostProcess Start()
    {
        var (pipeName, token) = GenerateSessionIdentity();
        var executable = FindHostExecutable();

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            Arguments = $"--pipe {pipeName} --token {token}",
        };
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start the 32-bit device host.");

        return new HostProcess(pipeName, token) { _process = process };
    }

    public async ValueTask DisposeAsync()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// How long a just-started host gets to open its pipe. A cold .NET start of the 32-bit host can take
    /// well over 5 s on a slow or busy machine (the 7220's i5, or parallel test runs).
    /// </summary>
    public static readonly TimeSpan StartupConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Connects to this host, waiting up to <see cref="StartupConnectTimeout"/> for it to start, but
    /// failing at once if the process exits first (a missing x86 runtime or a crash then reports in
    /// well under a second instead of waiting the full time).
    /// </summary>
    /// <exception cref="InvalidOperationException">The host process exited before accepting a connection.</exception>
    /// <exception cref="TimeoutException">The host did not open its pipe in time.</exception>
    public async Task<HostConnection> ConnectAsync(CancellationToken cancellationToken = default)
    {
        Process process;
        lock (_gate)
            process = _process ?? throw new ObjectDisposedException(nameof(HostProcess));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectTask = HostConnection.ConnectAsync(PipeName, Token, StartupConnectTimeout, linked.Token);
        var exitTask = process.WaitForExitAsync(linked.Token);

        if (await Task.WhenAny(connectTask, exitTask).ConfigureAwait(false) == exitTask
            && exitTask.IsCompletedSuccessfully)
        {
            linked.Cancel();
            try { await connectTask.ConfigureAwait(false); } catch { /* replaced by the exit error below */ }
            throw new InvalidOperationException(
                $"The 32-bit device host exited (code {SafeExitCode(process)}) before accepting a connection.{DescribeExit(process)}");
        }

        linked.Cancel(); // stop watching for exit
        try { await exitTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        return await connectTask.ConfigureAwait(false);
    }

    private static string SafeExitCode(Process process)
    {
        try { return $"0x{unchecked((uint)process.ExitCode):X8}"; }
        catch { return "unknown"; }
    }

    // 0x80008081–0x800080A2 are the .NET host's own startup errors (hostfxr/hostpolicy), raised before
    // any of our code runs: usually a missing or damaged x86 .NET 8 runtime next to the app.
    private static string DescribeExit(Process process)
    {
        try
        {
            var code = unchecked((uint)process.ExitCode);
            return code is >= 0x80008081 and <= 0x800080A2
                ? " The .NET runtime could not start the host; check that the x86 .NET 8 runtime is installed and not damaged."
                : "";
        }
        catch
        {
            return "";
        }
    }
}
