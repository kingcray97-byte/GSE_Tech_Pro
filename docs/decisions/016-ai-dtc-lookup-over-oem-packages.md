# ADR-016 — AI DTC/PID reference lookup over installed OEM packages

- **Status:** Accepted
- **Date:** 2026-11-28
- **Owner:** architect

## Context

A technician asks Tech Chat: *"is P3750 a Paccar code, and what is its numeric code?"* The answer must
(a) be correct, (b) name the package and version it came from as a citation, (c) never invent a
description, and (d) never imply the code is confirmed for that vehicle.

Ground truth (verified in code, 2026-11-28):

- OEM packages are already indexed into a **separate SQLite file** `%ProgramData%\GseTechPro\oem\oem-index.db`
  by the C# loader (`OemPackageIndex.cs`). The schema is `oem_package`, `oem_active`, `oem_dtc`,
  `oem_pid`, plus `oem_dtc_fts` / `oem_pid_fts`. `oem_active(package_id, version)` marks the one
  version queries see. The file is **derived data**: it is rebuilt from the installed packages and can be
  deleted. Connections are opened per call, `ReadWriteCreate`, `PRAGMA busy_timeout=5000`, no WAL,
  `PRAGMA user_version=1`.
- The **C# loader is the single validation implementation**: it verifies hashes, format version and
  `engineApi`, then writes the index. The Python service must **not** re-parse `.gseoem` JSON.
- A chat tool named **`lookup_dtc` already exists** (`ai-service/tools/gse_tools.py`) and reads the
  **built-in `dtc_library`** table (SPN/FMI, OBD, manufacturer). It does *not* read OEM packages. The new
  capability must use **different names** (`lookup_oem_dtc`, `lookup_oem_pid`) to avoid a collision.
- `ToolSource(kind="dtc", …)` and `CitationKind = Literal["manual-page", "work-order", "dtc"]` already
  exist; `app/chat.py::_to_citation` maps `kind="dtc"` to a `Citation(kind="dtc", display_text=…)`. No
  wire-model change is needed for citations.
- The service already opens the main DB read-only (`rag/db.py::connect(..., readonly=True)`), and learns
  its paths from `--db` / config / environment (`app/main.py`, `rag/config.py`). There is no `oem` config
  section and no `--oem-index` argument today.
- `app/routing.py::CLOUD_SAFE_TOOLS = frozenset({"search_manuals"})` gates which tools may run on the
  cloud route when job details are stripped (ADR-013 rule 3).
- Every shipped package in the current batch is **tier 0**: display code, numeric code, PID name.
  Descriptions are almost always `null`; there are no units, scaling, addressing, request templates or
  procedures. The C# UI already encodes the honest behaviour in `OemDtcText.Resolve`
  (`HasPackageText=false` + `NoDescriptionNote = "no description in package"`, and the caller keeps the
  built-in library text). The AI path must not diverge from that behaviour.

## Decision

### 1. Data access — read `oem-index.db` read-only (the Python service does not re-validate)

The Python service reads `<oem-root>\oem-index.db` **read-only**, exactly the way it reads the main
database. It never parses a `.gseoem` package and never writes the index.

- **One validation implementation.** Only the C# loader validates and indexes; Python runs plain
  `SELECT`s against the derived index. A second loader/validator in Python is explicitly rejected.
- **Index staleness / mid-rebuild.** Python opens a **fresh read-only connection per query** (never a
  cached handle) so it always sees the current `oem_active` marks. `mode=ro` URI so a missing file is
  never created. A read that races an install (short, serialized by the store's `_gate`) waits on
  `busy_timeout=5000`; if it still fails with `sqlite3.OperationalError`, the tool returns
  "unavailable, try again" — never a wrong answer.
- **Absent index / schema drift.** `PRAGMA user_version` must equal `1`; a missing file, missing tables,
  or a different version returns a deterministic "OEM reference lookup is unavailable" (and the model is
  told not to guess). No schema is created, migrated, or repaired from Python.
- **Tablet cost.** The index holds only the extracted columns (a probe: 257 DTC + 682 PID rows), far
  smaller than the package JSONs. Per-call open/close, no pooling, indexed lookups, no GPU — well inside
  the CPU-only 8 GB budget, run in FastAPI's thread pool.

**Alternatives rejected:**

- **(ii) Copy OEM rows into the main DB.** Rejected — this is precisely the "store OEM data in the main
  SQLite DB" alternative ADR-015 already rejected: it mixes versioned, replaceable content with
  per-tablet user data, couples the DB migration path to OEM releases, and complicates rollback. It would
  also add a C#↔DB copy step whose staleness is *worse* than the index (two copies to keep in sync).
- **(iii) App exposes a localhost lookup endpoint.** Rejected — a new reverse HTTP dependency
  (service → app) that only re-exposes what `oem-index.db` already holds. It adds a surface to
  authenticate and keep alive, and breaks when the app is closed while the service is still answering. It
  buys nothing over reading the file.

### 2. Tool contract

Two narrow tools, not one overloaded tool, matching the two index tables and the C# query seam:

| | `lookup_oem_dtc` | `lookup_oem_pid` |
|---|---|---|
| Reads | `oem_dtc` (joined to `oem_active`) | `oem_pid` (joined to `oem_active`) |
| Key | `display_code` (exact, `COLLATE NOCASE`), then `numeric_code` | `pid_id` (exact) |
| FTS | `oem_dtc_fts` (free-text only) | `oem_pid_fts` (free-text only) |

**`lookup_oem_dtc` arguments** (pydantic model the registry validates):

- `code` (str, required, 1–40): display code (e.g. `P3750`) or numeric code (e.g. `3750`). Trimmed,
  case-insensitive, internal whitespace collapsed.
- `make` (str, optional, 1–64): make hint for ordering when several packages claim the code (e.g.
  `Paccar`). Never used to assert fitment.
- `package_id` (str, optional, 1–64): restrict to one package (from a prior result or context).
- `free_text` (str, optional, 1–200): when the technician has no exact code, FTS search over
  code/description/system.

**`lookup_oem_pid` arguments:** `pid_id` (str, required, 1–40), `package_id` (optional),
`free_text` (optional).

**Output** — a JSON object in the tool result `content`, plus `ToolSource(kind="dtc", display_text=…)`
citations (one per match; the model never invents a source):

```json
{
  "found": true,
  "matches": [
    {
      "package_id": "paccar",
      "version": "1.0.0",
      "display_code": "P3750",
      "numeric_code": "3750",
      "has_description": false,
      "description": null,
      "system": null,
      "severity": null,
      "spn": null,
      "fmi": null,
      "protocol": null,
      "source": null
    }
  ],
  "note": "Reference content for this make only; NOT confirmation the code applies to this vehicle."
}
```

`lookup_oem_pid` outputs the analogous `pid_id`, `name`, `description`, `unit`, `scaling_kind`, `scale`,
`scale_offset`, `source`, each nullable, with `has_description`/`has_name` flags.

**Match semantics.** Normalize by trim + collapse internal whitespace + uppercase compare (the C# index
already keys on `COLLATE NOCASE`). Resolution order: exact `display_code` match (active packages) → if
none, exact `numeric_code` match (numeric codes are shared, so this returns all active packages claiming
it) → if none, `free_text` FTS. `free_text` uses the **same transformation as the C# `BuildMatch`**: each
word becomes a quoted prefix term `"word"*`, all ANDed, capped at 16 terms. Prefix matching is *not*
applied to exact-code resolution (a partial code is an FTS `free_text` search, not an exact hit).

**Ordering.** (1) `package_id` containing `make` (case-insensitive substring) first; (2) then
`package_id` ascending; (3) then `version` descending. **Cap: 10 matches** (the registry already clips
the result to 1500 chars).

**Not found.** No installed packages / missing index / schema mismatch → `found=false`,
`note="OEM reference lookup is unavailable: no OEM packages are installed."` A present index with no
match → `found=false`, `note="No installed OEM package lists this code. It may be a built-in library code
or from a make whose package is not installed. Do not invent a meaning or numeric code."` The tool must
**never** imply the code does not exist — only that no installed package covers it.

### 3. Path plumbing

The OEM root is `%ProgramData%\GseTechPro\oem` by default, overridable via the environment variable
`GSETECHPRO_OEM_ROOT` (the app already honours this — `OemPackageServices.RootEnvironmentVariable`). The
service resolves the index path in this order:

1. `--oem-index <path>` CLI argument (the app passes this when it spawns the service, so a custom root is
   always honoured) — new, additive to `app/main.py`;
2. `oem.index_path` config key (new `oem` section in `rag/config.py`, default empty) — standalone dev;
3. environment `GSETECHPRO_OEM_ROOT` → `<root>\oem-index.db`, else
   `%ProgramData%\GseTechPro\oem\oem-index.db`.

This mirrors the existing `--db` / `GSE_TECH_PRO_DB` / `%LOCALAPPDATA%` convention, so there is one source
of truth for the root and no new Core wire contract.

### 4. Routing — OEM reference is *not* job data

`lookup_oem_dtc` / `lookup_oem_pid` read only shipped reference content; they accept **no** asset,
work-order, or vehicle ids and return only package provenance. They are therefore safe on every route,
including the cloud route with job details stripped, exactly like `search_manuals`: add both names to
`CLOUD_SAFE_TOOLS` (ADR-013 rule 3). The built-in `lookup_dtc` (reads `dtc_library`) is out of scope for
this decision and stays as it is.

### 5. Citation and honesty rules (binding on the tool output and the prompt)

1. Each match cites `"<package_id> v<version>"` (plus the row's `source` provenance string when present)
   as a `kind="dtc"` citation, so the technician sees *which package said it*.
2. `has_description=false` ⇒ the model says **"no description in package"** (the C# UI's
   `NoDescriptionNote`) and must not state a description; if the built-in library has text it is surfaced
   only via the built-in `lookup_dtc` tool, never attributed to the OEM package.
3. A tier-0 make-level match is **reference content for the make**, never "confirmed for this
   model/year/vehicle". The model phrases it as "may apply / is listed for this make", and fitment is
   confirmed only by the app's active-package session for the connected vehicle.
4. Never imply live communication: the tool reads shipped reference data only.
5. Never offer clear/actuator/procedure actions from a tier-0 package. The index holds no procedures;
   the tool must not suggest any.

## Consequences

- `ai-engineer` implements `ai-service/tools/oem_lookup.py` (`lookup_oem_dtc`, `lookup_oem_pid`),
  registers both in `tools/catalog.py`, adds the `--oem-index` CLI arg and `oem.index_path` config key,
  and extends `CLOUD_SAFE_TOOLS`. Tests use a **synthetic** `oem-index.db` fixture (same DDL, a few
  inserted rows) so CI needs neither `data/oem-packages/` nor `Reference/`.
- `ui-winui` passes `--oem-index "<root>\oem-index.db"` when spawning the service
  (`AiServiceLauncher.TrySpawn`); until then the env/ProgramData default covers it.
- `database` owns the `oem-index.db` schema (unchanged here). The schema below is the **normative
  cross-language contract**; a future schema bump (`user_version`) is a coordinated change, not silent.

### Normative `oem-index.db` schema (v1)

```sql
CREATE TABLE oem_package (package_id TEXT NOT NULL, version TEXT NOT NULL,
  indexed_utc TEXT NOT NULL, dtc_count INTEGER NOT NULL, pid_count INTEGER NOT NULL,
  PRIMARY KEY (package_id, version));
CREATE TABLE oem_active (package_id TEXT PRIMARY KEY, version TEXT NOT NULL);
CREATE TABLE oem_dtc (id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL,
  display_code TEXT NOT NULL, numeric_code TEXT, description TEXT, system_name TEXT, severity TEXT,
  spn INTEGER, fmi INTEGER, protocol TEXT, source TEXT);
CREATE UNIQUE INDEX ux_oem_dtc_code ON oem_dtc(package_id, version, display_code COLLATE NOCASE);
CREATE INDEX ix_oem_dtc_code ON oem_dtc(display_code COLLATE NOCASE);
CREATE TABLE oem_pid (id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL,
  pid_id TEXT NOT NULL, name TEXT, description TEXT, unit TEXT, scaling_kind TEXT NOT NULL,
  scale REAL, scale_offset REAL, source TEXT);
CREATE UNIQUE INDEX ux_oem_pid_id ON oem_pid(package_id, version, pid_id);
CREATE VIRTUAL TABLE oem_dtc_fts USING fts5(display_code, description, system_name,
  tokenize='unicode61 remove_diacritics 2');
CREATE VIRTUAL TABLE oem_pid_fts USING fts5(pid_id, name, description, unit,
  tokenize='unicode61 remove_diacritics 2');
```

Open items (explicit, not silently decided here):

- The index stores `package_id`, not the human package name or `tier`; citations therefore read
  `"<package_id> v<version>"`. Adding `name`/`tier` columns to `oem_package` would make citations friendlier
  and is a `database`-owned additive schema change (bump `user_version` to 2), not required for this slice.
- This decision does not amend ADR-015 §5a/§5b (OBD II off raw channels, real-device raw reads). The AI
  lookup is read-only reference text and issues no bus traffic; the safety gates there are untouched.
