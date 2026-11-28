# oem-packager (developer-side)

Turns NEXIQ eTechnician data into OEM data packages (`.gseoem`, ADR-015). **Developer tool only.** It is never
shipped on the tablet, never run by the installer, and never copies `Reference/` into the repo. Only derived JSON
and the built package are committed (under `data/oem-packages/`).

Runtime dependencies: Python 3.12+ standard library. `pytest` is for tests only.

## Commands (run from `tools/oem-packager`)

```
python -m oem_packager import-nexiq --bin <X.BIN> [--en <X.EN>] --id <id> --name <name> --version <semver> [--model <family>] --out <dir>
python -m oem_packager merge --src <dir> [--src <dir> ...] --id <id> --name <name> --version <semver> --out <dir>
python -m oem_packager build --src <dir> --out <file.gseoem>
python -m oem_packager validate <file.gseoem | dir> [--json]
python scripts/make_allison.py          # regenerates data/oem-packages/allison end to end
python -m pytest                        # 87 tests; the real-data tests skip when Reference/ is absent
```

`import-nexiq` loads `parser.py` / `en_parser.py` **by path** from `Reference/Heavy duty OEM/bin_parser`
(override with `--reference-dir` or `--parser-dir`). It does not copy them.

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