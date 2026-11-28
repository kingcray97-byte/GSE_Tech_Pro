using System.Text;
using GseTechPro.Core.Contracts;
using GseTechPro.Core.Enums;
using Microsoft.Data.Sqlite;

namespace GseTechPro.Oem;

/// <summary>One DTC found in an installed package's index.</summary>
public sealed record OemDtcHit
{
    public string PackageId { get; init; } = "";
    public SemanticVersion Version { get; init; }
    public string DisplayCode { get; init; } = "";
    public string? NumericCode { get; init; }
    public string? Description { get; init; }
    public string? System { get; init; }
    public string? Severity { get; init; }
    public int? Spn { get; init; }
    public int? Fmi { get; init; }
    public ProtocolType? Protocol { get; init; }
    public string? Source { get; init; }

    /// <summary>Canonical (package id, display code) key (<see cref="OemPackageKeys.DtcKey"/>).</summary>
    public string Key => OemPackageKeys.DtcKey(PackageId, DisplayCode);
}

/// <summary>One PID found in an installed package's index (names/units/scaling summary).</summary>
public sealed record OemPidHit
{
    public string PackageId { get; init; } = "";
    public SemanticVersion Version { get; init; }
    public string PidId { get; init; } = "";
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Unit { get; init; }
    public string ScalingKind { get; init; } = OemPidScaling.Linear;
    public double? Scale { get; init; }
    public double? Offset { get; init; }
    public string? Source { get; init; }
}

/// <summary>
/// SQLite FTS5 index over package DTC and PID text, kept in its own file (default
/// <c>%ProgramData%\GseTechPro\oem\oem-index.db</c>) so the main database needs no migration. Rows are
/// keyed by (package id, version); queries only see the version marked active. The index is derived
/// data: it can be deleted and is rebuilt from the installed package files. Connections are opened
/// per call without pooling, so the file can be deleted when idle.
/// </summary>
public sealed class OemPackageIndex
{
    private const int SchemaVersion = 1;

    private readonly string _dbPath;
    private readonly object _initLock = new();
    private bool _initialized;

    public OemPackageIndex(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("An index database path is required.", nameof(databasePath));
        _dbPath = Path.GetFullPath(databasePath);
    }

    /// <summary>Path of the index file.</summary>
    public string DatabasePath => _dbPath;

    // ---------- write side (used by the store) ----------

    /// <summary>Replaces all rows for (<paramref name="packageId"/>, <paramref name="version"/>) in one transaction.</summary>
    public void ReplacePackage(
        string packageId, SemanticVersion version, IReadOnlyList<OemDtc> dtcs, IReadOnlyList<OemPid> pids)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        DeleteRows(connection, transaction, packageId, version);

        var ver = version.ToString();
        using (var insert = connection.CreateCommand())
        using (var fts = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = @"INSERT INTO oem_dtc(package_id, version, display_code, numeric_code, description,
                                   system_name, severity, spn, fmi, protocol, source)
                                   VALUES($p,$v,$code,$num,$desc,$sys,$sev,$spn,$fmi,$proto,$src);
                                   SELECT last_insert_rowid();";
            fts.Transaction = transaction;
            fts.CommandText = "INSERT INTO oem_dtc_fts(rowid, display_code, description, system_name) VALUES($id,$code,$desc,$sys)";
            foreach (var name in new[] { "$p", "$v", "$code", "$num", "$desc", "$sys", "$sev", "$spn", "$fmi", "$proto", "$src" })
                insert.Parameters.Add(new SqliteParameter(name, null));
            foreach (var name in new[] { "$id", "$code", "$desc", "$sys" })
                fts.Parameters.Add(new SqliteParameter(name, null));

            foreach (var dtc in dtcs)
            {
                Set(insert, "$p", packageId);
                Set(insert, "$v", ver);
                Set(insert, "$code", dtc.DisplayCode);
                Set(insert, "$num", dtc.NumericCode);
                Set(insert, "$desc", dtc.Description);
                Set(insert, "$sys", dtc.System);
                Set(insert, "$sev", dtc.Severity);
                Set(insert, "$spn", dtc.Spn);
                Set(insert, "$fmi", dtc.Fmi);
                Set(insert, "$proto", dtc.Protocol?.ToString());
                Set(insert, "$src", dtc.Source);
                var id = (long)insert.ExecuteScalar()!;

                Set(fts, "$id", id);
                Set(fts, "$code", dtc.DisplayCode);
                Set(fts, "$desc", dtc.Description);
                Set(fts, "$sys", dtc.System);
                fts.ExecuteNonQuery();
            }
        }

        using (var insert = connection.CreateCommand())
        using (var fts = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = @"INSERT INTO oem_pid(package_id, version, pid_id, name, description, unit,
                                   scaling_kind, scale, scale_offset, source)
                                   VALUES($p,$v,$pid,$name,$desc,$unit,$kind,$scale,$off,$src);
                                   SELECT last_insert_rowid();";
            fts.Transaction = transaction;
            fts.CommandText = "INSERT INTO oem_pid_fts(rowid, pid_id, name, description, unit) VALUES($id,$pid,$name,$desc,$unit)";
            foreach (var name in new[] { "$p", "$v", "$pid", "$name", "$desc", "$unit", "$kind", "$scale", "$off", "$src" })
                insert.Parameters.Add(new SqliteParameter(name, null));
            foreach (var name in new[] { "$id", "$pid", "$name", "$desc", "$unit" })
                fts.Parameters.Add(new SqliteParameter(name, null));

            foreach (var pid in pids)
            {
                Set(insert, "$p", packageId);
                Set(insert, "$v", ver);
                Set(insert, "$pid", pid.Id);
                Set(insert, "$name", pid.Name);
                Set(insert, "$desc", pid.Description);
                Set(insert, "$unit", pid.Unit);
                Set(insert, "$kind", pid.ScalingKind);
                Set(insert, "$scale", pid.Scale);
                Set(insert, "$off", pid.Offset);
                Set(insert, "$src", pid.Source);
                var id = (long)insert.ExecuteScalar()!;

                Set(fts, "$id", id);
                Set(fts, "$pid", pid.Id);
                Set(fts, "$name", pid.Name);
                Set(fts, "$desc", pid.Description);
                Set(fts, "$unit", pid.Unit);
                fts.ExecuteNonQuery();
            }
        }

        Exec(connection, transaction,
            "INSERT OR REPLACE INTO oem_package(package_id, version, indexed_utc, dtc_count, pid_count) VALUES($p,$v,$t,$d,$i)",
            ("$p", packageId), ("$v", ver), ("$t", DateTime.UtcNow.ToString("O")), ("$d", dtcs.Count), ("$i", pids.Count));
        transaction.Commit();
    }

    /// <summary>Deletes every row of one package version (and clears it from the active table if it was active).</summary>
    public void RemovePackage(string packageId, SemanticVersion version)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        DeleteRows(connection, transaction, packageId, version);
        Exec(connection, transaction, "DELETE FROM oem_active WHERE package_id=$p AND version=$v",
            ("$p", packageId), ("$v", version.ToString()));
        transaction.Commit();
    }

    /// <summary>Marks <paramref name="version"/> as the version queries see for the package; null = none (removed).</summary>
    public void SetActive(string packageId, SemanticVersion? version)
    {
        using var connection = Open();
        if (version is null)
            Exec(connection, null, "DELETE FROM oem_active WHERE package_id=$p", ("$p", packageId));
        else
            Exec(connection, null, "INSERT OR REPLACE INTO oem_active(package_id, version) VALUES($p,$v)",
                ("$p", packageId), ("$v", version.Value.ToString()));
    }

    /// <summary>True when rows for this package version exist.</summary>
    public bool IsIndexed(string packageId, SemanticVersion version)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM oem_package WHERE package_id=$p AND version=$v";
        command.Parameters.AddWithValue("$p", packageId);
        command.Parameters.AddWithValue("$v", version.ToString());
        return command.ExecuteScalar() is not null;
    }

    /// <summary>All indexed (package id, version) pairs.</summary>
    public IReadOnlyList<(string PackageId, SemanticVersion Version)> IndexedPackages()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT package_id, version FROM oem_package";
        using var reader = command.ExecuteReader();
        var result = new List<(string, SemanticVersion)>();
        while (reader.Read())
            result.Add((reader.GetString(0), SemanticVersion.Parse(reader.GetString(1))));
        return result;
    }

    /// <summary>The active version recorded for each package id.</summary>
    public IReadOnlyDictionary<string, SemanticVersion> ActiveVersions()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT package_id, version FROM oem_active";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, SemanticVersion>(StringComparer.Ordinal);
        while (reader.Read())
            result[reader.GetString(0)] = SemanticVersion.Parse(reader.GetString(1));
        return result;
    }

    // ---------- query side ----------

    /// <summary>Exact display-code lookup in the active version of <paramref name="packageId"/> (case-insensitive).</summary>
    public OemDtcHit? FindDtc(string packageId, string displayCode)
    {
        var hits = QueryDtcs(
            "WHERE d.package_id=$p AND d.display_code=$code COLLATE NOCASE",
            new (string, object)[] { ("$p", packageId), ("$code", displayCode) }, 1);
        return hits.Count > 0 ? hits[0] : null;
    }

    /// <summary>Exact display-code lookup across every active package (case-insensitive).</summary>
    public IReadOnlyList<OemDtcHit> FindDtcByCode(string displayCode) =>
        QueryDtcs("WHERE d.display_code=$code COLLATE NOCASE ORDER BY d.package_id",
            new (string, object)[] { ("$code", displayCode) }, 200);

    /// <summary>Full-text search over DTC code, description and system in active packages (best match first).</summary>
    public IReadOnlyList<OemDtcHit> SearchDtcs(string query, string? packageId = null, int limit = 50)
    {
        var match = BuildMatch(query);
        if (match is null)
            return Array.Empty<OemDtcHit>();

        var filter = packageId is null ? "" : "AND d.package_id=$p ";
        var parameters = new List<(string, object)> { ("$m", match) };
        if (packageId is not null)
            parameters.Add(("$p", packageId));
        return QueryDtcs(
            $"JOIN oem_dtc_fts ON oem_dtc_fts.rowid=d.id WHERE oem_dtc_fts MATCH $m {filter}ORDER BY oem_dtc_fts.rank",
            parameters.ToArray(), limit);
    }

    /// <summary>Exact PID id lookup in the active version of <paramref name="packageId"/>.</summary>
    public OemPidHit? FindPid(string packageId, string pidId)
    {
        var hits = QueryPids("WHERE p.package_id=$p AND p.pid_id=$id",
            new (string, object)[] { ("$p", packageId), ("$id", pidId) }, 1);
        return hits.Count > 0 ? hits[0] : null;
    }

    /// <summary>Full-text search over PID id, name, description and unit in active packages.</summary>
    public IReadOnlyList<OemPidHit> SearchPids(string query, string? packageId = null, int limit = 50)
    {
        var match = BuildMatch(query);
        if (match is null)
            return Array.Empty<OemPidHit>();

        var filter = packageId is null ? "" : "AND p.package_id=$p ";
        var parameters = new List<(string, object)> { ("$m", match) };
        if (packageId is not null)
            parameters.Add(("$p", packageId));
        return QueryPids(
            $"JOIN oem_pid_fts ON oem_pid_fts.rowid=p.id WHERE oem_pid_fts MATCH $m {filter}ORDER BY oem_pid_fts.rank",
            parameters.ToArray(), limit);
    }

    /// <summary>
    /// Turns free text into a safe FTS5 expression: each word becomes a quoted prefix term, all must match.
    /// Returns null when the text has no searchable characters.
    /// </summary>
    internal static string? BuildMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var terms = new List<string>();
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length > 0)
            {
                terms.Add("\"" + word + "\"*");
                word.Clear();
            }
        }

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
                word.Append(ch);
            else
                Flush();
        }

        Flush();
        return terms.Count == 0 ? null : string.Join(" ", terms.Take(16));
    }

    private IReadOnlyList<OemDtcHit> QueryDtcs(string clause, (string Name, object Value)[] parameters, int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            @"SELECT d.package_id, d.version, d.display_code, d.numeric_code, d.description, d.system_name,
                     d.severity, d.spn, d.fmi, d.protocol, d.source
              FROM oem_dtc d JOIN oem_active a ON a.package_id=d.package_id AND a.version=d.version " +
            clause + " LIMIT $limit";
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var result = new List<OemDtcHit>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new OemDtcHit
            {
                PackageId = reader.GetString(0),
                Version = SemanticVersion.Parse(reader.GetString(1)),
                DisplayCode = reader.GetString(2),
                NumericCode = Str(reader, 3),
                Description = Str(reader, 4),
                System = Str(reader, 5),
                Severity = Str(reader, 6),
                Spn = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                Fmi = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                Protocol = Enum.TryParse<ProtocolType>(Str(reader, 9), out var protocol) ? protocol : null,
                Source = Str(reader, 10),
            });
        }

        return result;
    }

    private IReadOnlyList<OemPidHit> QueryPids(string clause, (string Name, object Value)[] parameters, int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            @"SELECT p.package_id, p.version, p.pid_id, p.name, p.description, p.unit, p.scaling_kind,
                     p.scale, p.scale_offset, p.source
              FROM oem_pid p JOIN oem_active a ON a.package_id=p.package_id AND a.version=p.version " +
            clause + " LIMIT $limit";
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var result = new List<OemPidHit>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new OemPidHit
            {
                PackageId = reader.GetString(0),
                Version = SemanticVersion.Parse(reader.GetString(1)),
                PidId = reader.GetString(2),
                Name = Str(reader, 3),
                Description = Str(reader, 4),
                Unit = Str(reader, 5),
                ScalingKind = reader.GetString(6),
                Scale = reader.IsDBNull(7) ? null : reader.GetDouble(7),
                Offset = reader.IsDBNull(8) ? null : reader.GetDouble(8),
                Source = Str(reader, 9),
            });
        }

        return result;
    }

    // ---------- plumbing ----------

    private static string? Str(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static void Set(SqliteCommand command, string name, object? value) =>
        command.Parameters[name].Value = value ?? DBNull.Value;

    private static void Exec(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static void DeleteRows(SqliteConnection connection, SqliteTransaction transaction, string packageId, SemanticVersion version)
    {
        var p = ("$p", (object)packageId);
        var v = ("$v", (object)version.ToString());
        Exec(connection, transaction, "DELETE FROM oem_dtc_fts WHERE rowid IN (SELECT id FROM oem_dtc WHERE package_id=$p AND version=$v)", p, v);
        Exec(connection, transaction, "DELETE FROM oem_pid_fts WHERE rowid IN (SELECT id FROM oem_pid WHERE package_id=$p AND version=$v)", p, v);
        Exec(connection, transaction, "DELETE FROM oem_dtc WHERE package_id=$p AND version=$v", p, v);
        Exec(connection, transaction, "DELETE FROM oem_pid WHERE package_id=$p AND version=$v", p, v);
        Exec(connection, transaction, "DELETE FROM oem_package WHERE package_id=$p AND version=$v", p, v);
    }

    private SqliteConnection Open()
    {
        EnsureInitialized();
        return OpenRaw();
    }

    private SqliteConnection OpenRaw()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (_initLock)
        {
            if (_initialized)
                return;

            var directory = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using var connection = OpenRaw();
            long version;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA user_version";
                version = (long)command.ExecuteScalar()!;
            }

            if (version != SchemaVersion)
            {
                // Derived data: drop whatever an older/newer build left and let the store re-index.
                foreach (var drop in new[]
                         { "oem_dtc_fts", "oem_pid_fts", "oem_dtc", "oem_pid", "oem_package", "oem_active" })
                    Exec(connection, null, $"DROP TABLE IF EXISTS {drop}");
            }

            Exec(connection, null, @"
CREATE TABLE IF NOT EXISTS oem_package (
    package_id TEXT NOT NULL, version TEXT NOT NULL, indexed_utc TEXT NOT NULL,
    dtc_count INTEGER NOT NULL, pid_count INTEGER NOT NULL,
    PRIMARY KEY (package_id, version));
CREATE TABLE IF NOT EXISTS oem_active (package_id TEXT PRIMARY KEY, version TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS oem_dtc (
    id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL, display_code TEXT NOT NULL,
    numeric_code TEXT, description TEXT, system_name TEXT, severity TEXT, spn INTEGER, fmi INTEGER,
    protocol TEXT, source TEXT);
CREATE UNIQUE INDEX IF NOT EXISTS ux_oem_dtc_code ON oem_dtc(package_id, version, display_code COLLATE NOCASE);
CREATE INDEX IF NOT EXISTS ix_oem_dtc_code ON oem_dtc(display_code COLLATE NOCASE);
CREATE TABLE IF NOT EXISTS oem_pid (
    id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL, pid_id TEXT NOT NULL,
    name TEXT, description TEXT, unit TEXT, scaling_kind TEXT NOT NULL, scale REAL, scale_offset REAL, source TEXT);
CREATE UNIQUE INDEX IF NOT EXISTS ux_oem_pid_id ON oem_pid(package_id, version, pid_id);
CREATE VIRTUAL TABLE IF NOT EXISTS oem_dtc_fts USING fts5(
    display_code, description, system_name, tokenize='unicode61 remove_diacritics 2');
CREATE VIRTUAL TABLE IF NOT EXISTS oem_pid_fts USING fts5(
    pid_id, name, description, unit, tokenize='unicode61 remove_diacritics 2');");
            Exec(connection, null, $"PRAGMA user_version={SchemaVersion}");
            _initialized = true;
        }
    }
}

