using System.IO.Compression;

namespace GseTechPro.Oem.Internal;

/// <summary>One file in a package source (forward-slash relative path).</summary>
internal sealed record PackageEntry(string Path, long Length, long CompressedLength);

/// <summary>Uniform read access over a `.gseoem` zip or an unpacked package directory.</summary>
internal abstract class PackageSource : IDisposable
{
    /// <summary>Files only (directory entries are dropped).</summary>
    public List<PackageEntry> Entries { get; } = new();

    /// <summary>Structural problems found while enumerating (bad names, links, duplicates).</summary>
    public List<string> Problems { get; } = new();

    public abstract Stream OpenRead(PackageEntry entry);

    public virtual void Dispose()
    {
    }

    /// <summary>Opens a zip or a directory; never throws for unreadable input (see <see cref="Problems"/>).</summary>
    public static PackageSource Open(string path, int maxEntries)
    {
        if (Directory.Exists(path))
            return new DirectoryPackageSource(path, maxEntries);
        return new ZipPackageSource(path, maxEntries);
    }
}

internal sealed class ZipPackageSource : PackageSource
{
    private readonly ZipArchive? _zip;
    private readonly Dictionary<string, ZipArchiveEntry> _byPath = new(StringComparer.Ordinal);

    public ZipPackageSource(string path, int maxEntries)
    {
        try
        {
            if (!File.Exists(path))
            {
                Problems.Add($"Package file not found: {path}");
                return;
            }

            _zip = ZipFile.Open(path, ZipArchiveMode.Read);
            if (_zip.Entries.Count > maxEntries)
            {
                Problems.Add($"Package has {_zip.Entries.Count} entries; the limit is {maxEntries}.");
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _zip.Entries)
            {
                var name = entry.FullName;
                var isDirectory = name.EndsWith('/');
                var checkName = isDirectory ? name.TrimEnd('/') : name;
                if (checkName.Length == 0)
                {
                    Problems.Add("Zip contains an empty entry name.");
                    continue;
                }

                var error = PackagePathRules.Validate(checkName);
                if (error is not null)
                {
                    Problems.Add($"Unsafe zip entry '{name}': {error}");
                    continue;
                }

                if (isDirectory)
                    continue;

                if (!seen.Add(name))
                {
                    Problems.Add($"Duplicate zip entry '{name}'.");
                    continue;
                }

                Entries.Add(new PackageEntry(name, entry.Length, entry.CompressedLength));
                _byPath[name] = entry;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Problems.Add($"Package is not a readable zip: {ex.Message}");
        }
    }

    public override Stream OpenRead(PackageEntry entry) => _byPath[entry.Path].Open();

    public override void Dispose() => _zip?.Dispose();
}

internal sealed class DirectoryPackageSource : PackageSource
{
    private readonly string _root;
    private readonly int _maxEntries;

    public DirectoryPackageSource(string root, int maxEntries)
    {
        _maxEntries = maxEntries;
        _root = Path.GetFullPath(root);
        try
        {
            Walk(_root, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Problems.Add($"Package directory is not readable: {ex.Message}");
        }
    }

    private void Walk(string dir, string prefix)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(dir))
        {
            if (Entries.Count > _maxEntries)
            {
                if (Problems.Count == 0 || !Problems[^1].StartsWith("Package has more"))
                    Problems.Add($"Package has more than {_maxEntries} entries.");
                return;
            }

            var name = Path.GetFileName(path);
            var rel = prefix.Length == 0 ? name : prefix + "/" + name;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                Problems.Add($"Unsafe entry '{rel}': links/reparse points are not allowed.");
                continue;
            }

            var error = PackagePathRules.Validate(rel);
            if (error is not null)
            {
                Problems.Add($"Unsafe entry '{rel}': {error}");
                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                Walk(path, rel);
                continue;
            }

            var info = new FileInfo(path);
            Entries.Add(new PackageEntry(rel, info.Length, info.Length));
        }
    }

    public override Stream OpenRead(PackageEntry entry) =>
        new FileStream(Path.Combine(_root, entry.Path.Replace('/', Path.DirectorySeparatorChar)),
            FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
}

/// <summary>Path-safety rules for package entries (zip-slip and Windows-name hazards).</summary>
internal static class PackagePathRules
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Returns an error message, or null when <paramref name="path"/> is a safe relative path.</summary>
    public static string? Validate(string path)
    {
        if (path.Length == 0)
            return "empty path";
        if (path.Length > 240)
            return "path too long";
        if (path.StartsWith('/'))
            return "absolute path";
        if (path.Contains('\\'))
            return "backslash separator";
        if (path.Contains(':'))
            return "drive or stream marker";

        foreach (var ch in path)
        {
            if (ch < 0x20 || ch is '<' or '>' or '"' or '|' or '?' or '*')
                return "invalid character";
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0)
                return "empty path segment";
            if (segment is "." or "..")
                return "path traversal";
            if (segment.EndsWith('.') || segment.EndsWith(' '))
                return "segment ends with dot or space";

            var dot = segment.IndexOf('.');
            var stem = dot < 0 ? segment : segment[..dot];
            if (ReservedNames.Contains(stem))
                return "reserved device name";
        }

        return null;
    }

    /// <summary>True for a safe single file/directory segment used as an id on disk.</summary>
    public static bool IsSafeId(string id, bool lowerCaseOnly)
    {
        if (id.Length is 0 or > 64)
            return false;
        if (!char.IsAsciiLetterOrDigit(id[0]))
            return false;
        foreach (var ch in id)
        {
            var ok = char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-';
            if (lowerCaseOnly && char.IsAsciiLetterUpper(ch))
                ok = false;
            if (!ok)
                return false;
        }

        return Validate(id) is null;
    }
}

