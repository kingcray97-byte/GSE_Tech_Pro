using System.Text;
using System.Text.Json;
using GseTechPro.Core.Contracts;

namespace GseTechPro.Devices.Writes;

/// <summary>One line of the audit record. <see cref="Event"/> is "refused", "sending", "result" or "ended" (a test was stopped).</summary>
public sealed record DeviceWriteAuditLine
{
    public string AuditId { get; init; } = "";
    public string Event { get; init; } = "";
    public DateTimeOffset TimeUtc { get; init; }
    public string? WindowsUser { get; init; }
    public string? TechnicianId { get; init; }
    public string? Vin { get; init; }
    public OemRecordRef? Record { get; init; }
    public string? EcuId { get; init; }
    public string? RequestId { get; init; }
    public string? ResponseId { get; init; }
    public string? Payload { get; init; }
    public IReadOnlyList<PidValue>? Readings { get; init; }
    public IReadOnlyList<string>? Acknowledged { get; init; }
    public string? Outcome { get; init; }
    public string? Response { get; init; }
    public bool? EcuAnsweredAfterwards { get; init; }
    public string? Detail { get; init; }
    public bool IsSimulated { get; init; }
}

/// <summary>
/// Append-only audit record kept by the host (ADR-017 §7). Stays on the tablet; nothing deletes it. The "sending"
/// line is on disk before the request goes out, so a crash or power loss mid-write still leaves a trace.
/// </summary>
public sealed class DeviceWriteAudit
{
    private static readonly JsonSerializerOptions Json = new(DeviceWritePolicy.Json) { WriteIndented = false };
    private readonly object _gate = new();
    private readonly string _path;

    public DeviceWriteAudit(string? path = null) => _path = path ?? DefaultPath;

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GseTechPro", "audit", "device-writes.jsonl");

    /// <summary>Appends one line and flushes it to disk; throws when it cannot.</summary>
    public void Append(DeviceWriteAuditLine line)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(line, Json) + "\n");
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
    }
}
