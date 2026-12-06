using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;

namespace GseTechPro.Oem.Tests;

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gse-oem-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Builds `.gseoem` zips from obviously fake placeholder data.</summary>
internal sealed class PackageBuilder
{
    public static readonly SemanticVersion Engine = new(1, 1, 0);

    public string Id { get; set; } = "test.fake";
    public string Name { get; set; } = "Fake Test Package";
    public string Version { get; set; } = "0.1.0";
    public int Tier { get; set; } = 1;
    public int FormatVersion { get; set; } = 1;
    public int Priority { get; set; }
    public string EngineMin { get; set; } = "1.0.0";
    public string EngineMax { get; set; } = "1.9.0";
    public OemMatchRules Match { get; set; } = new() { Makes = new[] { "FakeMake" } };
    public List<string> Capabilities { get; } = new() { "read_dtc" };
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    public List<(string Name, byte[] Data)> RawEntries { get; } = new();
    public Dictionary<string, byte[]> TamperAfterHash { get; } = new(StringComparer.Ordinal);
    public bool OmitFromManifest { get; set; }
    public string? ManifestOverride { get; set; }

    public static PackageBuilder Default(string id = "test.fake", string version = "0.1.0")
    {
        var b = new PackageBuilder { Id = id, Version = version };
        b.SetEcus(new OemEcu { Id = "ecu-a", Name = "Fake ECU A" });
        b.SetDtcs(
            new OemDtc { DisplayCode = "FAKE-0001", NumericCode = "0001", Description = "Fake hydraulic pressure low", System = "transmission" },
            new OemDtc { DisplayCode = "FAKE-0002", NumericCode = "0001", Description = "Fake sensor circuit open", System = "transmission" },
            new OemDtc { DisplayCode = "FAKE-0003", Description = "Fake temperature high" });
        b.SetPids(
            new OemPid { Id = "fake_pid_1", Name = "Fake output speed", Unit = "rpm", Scale = 0.5, Offset = 0 },
            new OemPid { Id = "fake_pid_2", Name = "Fake sump temperature", Unit = "C", Scale = 1, Offset = -40 });
        b.SetVehicles(new OemVehicleEntry { Year = 2020, Make = "FakeMake", Model = "FakeModel", Region = VehicleRegion.HeavyDuty, EcuIds = new[] { "ecu-a" } });
        return b;
    }

    public PackageBuilder Put(string path, string text)
    {
        Files[path] = Encoding.UTF8.GetBytes(text);
        return this;
    }

    public PackageBuilder SetEcus(params OemEcu[] items) => Put("ecus.json", OemPackageJson.SerializeList(items));
    public PackageBuilder SetDtcs(params OemDtc[] items) => Put("dtcs.json", OemPackageJson.SerializeList(items));
    public PackageBuilder SetPids(params OemPid[] items) => Put("pids.json", OemPackageJson.SerializeList(items));
    public PackageBuilder SetServices(params OemServiceTemplate[] items) => Put("services.json", OemPackageJson.SerializeList(items));
    public PackageBuilder SetVehicles(params OemVehicleEntry[] items) => Put("vehicles.json", OemPackageJson.SerializeList(items));

    public OemPackageManifest BuildManifest()
    {
        var files = OmitFromManifest
            ? Array.Empty<OemFileEntry>()
            : Files.Select(f => new OemFileEntry
            {
                Path = f.Key,
                Sha256 = Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant(),
                SizeBytes = f.Value.Length,
            }).OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();

        return new OemPackageManifest
        {
            FormatVersion = FormatVersion,
            Id = Id,
            Name = Name,
            Version = SemanticVersion.Parse(Version),
            EngineApiMin = SemanticVersion.Parse(EngineMin),
            EngineApiMax = SemanticVersion.Parse(EngineMax),
            Tier = Tier,
            Priority = Priority,
            Match = Match,
            Capabilities = Capabilities.ToArray(),
            Files = files,
            Source = "Fake test data (not a real manual)",
            CoverageNote = "TODO: needs spec from manual",
        };
    }

    public string BuildZip(string path)
    {
        var manifestJson = ManifestOverride ?? OemPackageJson.SerializeManifest(BuildManifest());
        using var stream = new FileStream(path, FileMode.Create);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        Write(zip, "manifest.json", Encoding.UTF8.GetBytes(manifestJson));
        foreach (var (name, data) in Files)
            Write(zip, name, TamperAfterHash.TryGetValue(name, out var tampered) ? tampered : data);
        foreach (var (name, data) in RawEntries)
            Write(zip, name, data);
        return path;
    }

    public string BuildDirectory(string path)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "manifest.json"), ManifestOverride ?? OemPackageJson.SerializeManifest(BuildManifest()));
        foreach (var (name, data) in Files)
        {
            var target = Path.Combine(path, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, TamperAfterHash.TryGetValue(name, out var tampered) ? tampered : data);
        }

        return path;
    }

    private static void Write(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }
}
