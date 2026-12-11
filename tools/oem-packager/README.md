# oem-packager (developer-side)

Turns NEXIQ eTechnician data into OEM data packages (`.gseoem`, ADR-015). **Developer tool only.** It is never
shipped on the tablet, never run by the installer, and never copies `Reference/` into the repo. Only derived JSON
and the built package are committed (under `data/oem-packages/`).

Runtime dependencies: Python 3.12+ standard library. `pytest` is for tests only.

## Commands (run from `tools/oem-packager`)

```
python -m oem_packager import-nexiq --bin <X.BIN> [--en <X.EN>] --id <id> --name <name> --version <semver> [--model <family>] --out <dir>
python -m oem_packager import-pdx --pdx <X.pdx|extracted-dir> [--pdx ...] --id <id> --name <name> --version <semver> --make <make> [--model <name>] [--protocol <name> ...] --out <dir>
python scripts/inventory_coverage.py [--coverage-dir <dir>] [--out <file.csv>]   # read-only; one row per ODX module
python -m oem_packager merge --src <dir> [--src <dir> ...] --id <id> --name <name> --version <semver> --out <dir>
python -m oem_packager build --src <dir> --out <file.gseoem>
python -m oem_packager validate <file.gseoem | dir> [--json]
python -m oem_packager normalize --src <tree> --out <dir> [--region <r> ...] [--make <make> ...] [--priority <n>] [--protocol-map TOKEN=PROTOCOL ...] [--id <id>] [--version <semver>] [--no-transport-topology]
python -m oem_packager combine --src <tree> --src <tree> [...] --out <dir> --id <id> --name <name> --version <semver> [--make <make> ...] [--priority <n>] [--note-conflicts]
python -m oem_packager import-extended --staging <dir> --into <tree> [--add-missing-ecus]
python -m oem_packager import-topology --format ford-ids-ecus|vw-can-topology --csv <file> --into <tree> [--platform <p> ...] [--confidence <c>] [--add-missing-ecus]
python -m oem_packager import-opendbc --opendbc <opendbc checkout> --out <dir> [--brand <b> ...] [--version <semver>] [--priority <n>]
python -m oem_packager gaps --tree <tree> [--find <text>] [--limit <n>] [--write-staging <new dir>] [--json]
python -m oem_packager import-savvycan --staging <dir> (--into <tree> | --out <new tree>) [--overwrite] [--add-missing-ecus]
python -m oem_packager import-dbc --dbc <file.dbc|.kcd> [--dbc ...] --into <tree> [--network <id>] [--platform <p>] [--transmitter NODE=ECU_ID ...] [--confidence observed|unverified] [--overwrite]
python -m oem_packager generate-families [--families data/oem-packages/families.json] [--coverage-root <dir>] [--only <id>[,<id>...]] [--out-root data/oem-packages] [--json]
python scripts/make_allison.py          # regenerates data/oem-packages/allison (0.1.0, frozen) end to end. Do not run for 0.2.0
python -m pytest                        # the real-data tests skip when Reference/ is absent
```

## Automotive data and format 2 (ADR-015 section 11)

Format 2 adds four optional sections: `topology.json` (networks and per-bus ECU addressing), `coding.json`
(ECU coding / adaptation), `actuators.json` (bi-directional controls: `0x2F` I/O control or `0x31` routines) and
`resets.json` (service resets, relearns, ECU resets). Commands that add a section set `format_version: 2` and request
the matching capability (`ecu_coding`, `actuator_test`, `reset_services`). Trees without them stay format 1,
byte-identical to before. Every record has a `confidence` (`source`, `derived`, `observed`, `unverified`). A write
record needs a safety warning ref. An entry whose bus identifier is unknown is kept as documentation only (warning).

- `normalize` makes a tree written by another tool loader-valid: OEM transport tokens (`GMLAN_11`, `GM_UDS_29`,
  `FORD_UDS_CAN`, `ODIS_UDS_CAN`, `VCP_UDS_CAN`, `KWP2000`, `CLASS2`, `FIAT`) map to `uds` / `manufacturer`, and
  the raw token becomes a `topology.json` network (`kind` null: the token does not say which bus). Region `global`
  becomes `domestic`, `asian`, `european`, never `heavy_duty`. Ids the loader refuses get `fix_id` (kept as-is when
  valid, otherwise cleaned + SHA-1 suffix) with the raw id in `source`, and every reference is rewritten. Unknown
  tokens or regions stop the command before anything is written; map them with `--protocol-map` / `--region`.
  The input is read in place; `--out` is replaced.
- **Makes must be real vehicle makes.** The app compares the vehicle's make exactly (case-insensitive), so a group
  name (`GM`) or a tool name (`AutoEnginuity`) matches no vehicle. Use `normalize --make` (repeatable) to set the
  brand names the VIN decoder produces (for example `Chevrolet`, `GMC`, `Buick`, `Cadillac`).
- **Several packages per make are fine.** The app uses every installed package that matches a vehicle: the first in
  resolution order (priority, version, id) leads and supplies ECUs, PIDs and services; the others fill DTC text the
  lead lacks. Where packages word a code differently, the DTC row cites the package used and names the others, so
  module-dependent text is never hidden. Set `--priority` to choose the lead.
- `combine` merges loader-valid trees into one (DTCs by display code; two different descriptions or numeric codes
  are left null and listed in `import_report.json`; differing ECUs/services/sections keep the first and are
  reported; a PID id reused with another name gets a source-scoped id). Use it only when one package must replace
  several. Do not reuse an id the app already ships (`data/oem-packages/`): installing it would replace that package.
  `--note-conflicts` keeps the first `--src`'s DTC wording instead and appends each differing wording as
  `(<package id> wording: ...)`, for when you have decided which source leads.
- `import-extended` reads the CSV staging layout in `templates/extended/` (see `_example/`, fake data). List cells
  use `|`; numbers are decimal or `0x` hex; empty cells stay null. Rows upsert by id. `--add-missing-ecus` adds an
  ECU with null addressing for each referenced id that `ecus.json` lacks.
- `import-topology` reads extraction CSVs: `ford-ids-ecus` (Ford IDS `docs/ecus.csv`: one network per platform and
  baud, confidence `source`) and `vw-can-topology` (`Topology,ModuleAddressHex,PhysReq,PhysResp`: one network per
  vehicle topology, ECU ids `addr_XX`, confidence `unverified` by default; pass `--confidence derived` when the CAN
  ids come from the `0x700 + address` rule, as in the VCP6 export).
- `tests/test_automotive.py` rebuilds `tests/GseTechPro.Oem.Tests/TestData/example-format2.gseoem` and checks it
  byte for byte; the C# test opens the same file. Run with `GSE_REGEN_PARITY=1` after a deliberate change.

Measured 2026-12-06 on the CarOEM extraction trees (internal reference only, never committed): none of the 18 trees
validated before; after `normalize` (plus `import-topology` for Ford IDS and VCP6) all 18 build and open in
`OemPackageLoader`. With real makes set, a Chevrolet profile uses 12 packages (a GDS 2 package leads
at `--priority 30`, legacy GDS 2 sets at 20, `gm` at 10 as the last fallback; about 0.25 s and 37 MB to load), a Ford uses `ford-ids` + `ford`, a Volkswagen `odis-vw` +
`vcp6`. `CarOEM/build_gse_packages.py` reruns the whole conversion.

## opendbc (`import-opendbc`)

Reads an [opendbc](https://github.com/commaai/opendbc) checkout (comma.ai, MIT licence) and writes one tree per brand,
`opendbc-<brand>`. opendbc is never imported or run: `values.py` and `fingerprints.py` are read as Python syntax
trees, so no pycapnp is needed and none of its code executes.

- **ECUs**: every `(Ecu, address, sub-address)` in `FW_VERSIONS` and `FW_QUERY_CONFIG.extra_ecus`. The request
  id is the address openpilot queries; the response id follows opendbc's `get_rx_addr_for_tx_addr` (11-bit: +
  the query's `rx_offset`, default 0x8; 29-bit: last two bytes swapped). When the queries that cover an ECU
  use different offsets, the response id stays null and the conflict is reported. Functional ids are skipped.
- **Sub-addressed ECUs** (Toyota ISO-TP extended addressing) keep null ids in `ecus.json`; the shared id and
  the sub-address are only in `topology.json`, so nothing sends a plain request to a shared id.
- **topology.json**: one network per id width, confidence `observed` (openpilot saw these answer on real
  vehicles). Bus and bit rate are not stated, so they stay null.
- **vehicles.json**: one row per make/model/year from the `CarDocs` names, with the ECUs seen on that platform.
  `Škoda` is written `Skoda`, as the app's VIN decoder spells it.
- Tier 0 (no DTC text or PIDs), priority 5: below every OEM package, so it leads only for makes nothing else
  covers (Toyota, Honda, Hyundai/Kia/Genesis, Mazda, Nissan, Subaru, Tesla, …) and is a companion elsewhere.

To fill gaps from bus captures (scan tool + SavvyCAN), start from `templates/savvycan/` (input layout for a future
`import-savvycan` command; see its README).

`import-nexiq` loads `parser.py` / `en_parser.py` **by path** from `Reference/Heavy duty OEM/bin_parser`
(override with `--reference-dir` or `--parser-dir`). It does not copy them.

## Community CAN data (`oem_packager/canid.py`)

Readers: `parse_dbc` and `parse_kcd` (used by `import-dbc`) give `signals.json` messages (DBC start-bit numbering; KCD
big-endian offsets are converted), `parse_torque_csv` and `analyse_equation` give `pids.json` request fields
(service, identifier, byte offset, width, sign, scale and offset, only when the Torque equation is linear in
consecutive bytes; anything else keeps the equation in the description and leaves the position null). Equations are
parsed as syntax trees and evaluated only after every node is checked to be arithmetic. Community data is marked
`observed` or `unverified`, never `source`.

## ODX / PDX import (vendor coverage)

`import-pdx` reads ASAM ODX 2.2 from a `.pdx` (zip with `index.xml` and `*.odx-d`) or from an extracted folder.
It is stdlib only (`zipfile`, `xml.etree`); `odxtools` must never become a dependency. Inputs are read in place and
never copied into the repo. The source is the vendor pipeline output in `Reference/Heavy duty OEM/output/coverage`.

What ODX gives: DTC display codes and numeric trouble codes (an integer in the file, a decimal string in
`dtcs.json`), and DATA-OBJECT-PROP names with bit length, coded type and sometimes constraint limits. What it does
not give: units, scaling, CAN addressing, requests, or descriptions. Each `TEXT` repeats the display code, so
descriptions stay null. Packages built from it are **tier 0**.

- One ECU per DIAG-LAYER-CONTAINER. Its name is the module's own SHORT-NAME. A container id shared by several
  modules is qualified with the family id (`800023000000.CATENGINE`).
- Numeric family ids (for example `800023000000`) mean there is no family name. The import says so in the source
  text and does not invent one.
- Identical module files in different families keep their own ECUs. DTC and PID records are deduplicated.
- Conflicts (same DTC with a different numeric code or TEXT, same PID name with a different bit length or
  constraint) are left null, or the hint is omitted, and listed in `import_report.json`.
- Refusals name the file: unreadable zip, missing `index.xml`, an index that lists a missing or unsafe file,
  malformed XML, a root that is not `<ODX>`, a DOCTYPE or ENTITY declaration.
- **Size limit:** the packager allows 32 MiB per file and 64 MiB total (the app loader allows 64 MiB and 256 MiB;
  the packager stays lower for tablet memory). The whole 230-module coverage (about 18 MB of
  `pids.json`) is refused. Import one family per package. Every single family fits. `build` also refuses
  oversize content before it writes anything.

`scripts/inventory_coverage.py` re-measures the coverage folder (read-only). Measured 2026-11-28: 230 modules,
86,434 DTC rows, 92,301 PID rows, 0 errors. The 230 modules are 230 vendor folders. Grouping them into families is a
domain decision (`data/oem-packages/` owner).

## Family batch (`generate-families`)

`generate-families` turns the decision table `data/oem-packages/families.json` into one package per family. The table
is authoritative for name, version, priority, tier, match rules (`match.makes` is the whole list), coverage wording,
vehicle entries and source labels. `import_make` is recorded in the report only.

- **Paths.** Relative paths (`--families`, `--coverage-root`, `--out-root`, the table's `source_root` and each
  `base_package.path`) are relative to the repo root, so the command works from any folder. Absolute paths are kept.
- **Output.** For each family, `<out-root>/<output_dir without the data/oem-packages/ prefix>/` gets `manifest.json`,
  `ecus.json`, `dtcs.json`, `pids.json`, `services.json`, `vehicles.json`, `import_report.json`, `COVERAGE.md` and
  `<id>-<version>.gseoem`.
- **Dedupe.** Each distinct ODX document is imported once, keyed by SHA-256. Every source label that carries it is
  kept in provenance. The two WTEC labels are one document, so they contribute 243 DTC codes, not 486.
- **DTCs.** Keyed by display code, case-insensitive. A numeric trouble code or ODX TEXT that disagrees across
  documents is left null and listed in `import_report.json` and `COVERAGE.md`. Descriptions come only from TEXT that
  says more than the code.
- **PIDs.** Same id and same name: one row, provenance joined. Same id and different name: the second name gets a
  source-scoped id (`<id>_<sha1-8>`), and the collision is reported.
- **Allison 0.2.0 (`base_package`).** The 0.1.0 JSON is the base and is never regenerated. The WTEC document is merged
  in with these rules: a base row and its non-null description are kept; provenance is appended; a numeric code that
  is absent from the base row or disagrees with it is left null and reported. The base, `base/allison-0.1.0/`, is read
  only; the output is `data/oem-packages/allison/`.
- **Zero-DTC families.** These build with an empty `dtcs.json`, get `capabilities: []` (no read_dtc claim), and carry
  the `zero_dtc` coverage suffix.
- **Refusal.** Every selected family is read, merged, and checked in memory first. If any family fails (missing
  module, malformed ODX, tier claim the content does not support, schema error, or a generated JSON over the 16 MiB cap),
  nothing is written, and the error names the family. The generated `.gseoem` is checked with `validate` before the
  command reports success.
- **Determinism.** Collections are sorted, zip timestamps are fixed, and no clock values are written. Two runs are
  byte-identical, including the `.gseoem`.

## Layout written (ADR-015 section 1)

`manifest.json`, `ecus.json`, `dtcs.json`, `pids.json`, `services.json`, `vehicles.json`, optional `procedures/`
and `strings/`. The built zip lists SHA-256 and `size_bytes` for every other file. Build is deterministic: sorted
names and fixed timestamps (1980-01-01). Build refuses invalid source, and writes atomically.

## Id and safety rules

The validator mirrors `OemPackageLoader` and `PackagePathRules` in `src/GseTechPro.Oem`:
manifest id `^[a-z0-9][a-z0-9._-]{0,63}$`; ECU, PID, service and procedure ids `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`;
no trailing dot; no reserved device names; no control or `<>"|?*` characters in paths.
Tokens that break these rules are sanitized deterministically (`nexiq.safe_id`). A changed token gets a SHA-1
suffix so two tokens cannot collide. The raw token stays in the record's `source`.
State-changing UDS services need a manifest capability, a safety warning ref, and the correct `is_state_changing`.

## Tiers and merging

Tier is computed from content, never asserted. Tier 1 needs PID units. Tier 2 needs units and addressing.
`validate` rejects a tier claim the content does not support.

Allison is **one merged package** (`allison`, not three) because a make-level match cannot tell the generations
apart. Gen 4 1K/2K and 3K/4K share one DTC table in `Allison_Gen_4.EN`. DTCs are keyed by display code. Where two
families word the same code differently, the description is left null and both wordings are listed in COVERAGE.md.

## Known limits

Descriptions come from adjacent EN text. Each carries a confidence flag, and single-occurrence text is less
certain than corroborated text. PID units, scaling, CAN addressing, UDS DIDs, SPN/FMI and procedures are not in
the NEXIQ data, so they stay null / `TODO: needs spec from manual`. Vehicle entries are transmission families,
not OEM vehicle applications.