# OEM package family decisions

`families.json` is the decision table for the Phase 11 slice-2 batch generator. It defines package identity, importer make, manifest match rules, source modules, component catalog entries, merge policy, exclusions, and coverage wording. It does **not** assert verified vehicle fitment.

Generate the batch with the command under [Regeneration](#regeneration). Every package is tier 0.

The existing `allison/` package is **Allison v0.1.0 and is immutable**. Do not edit, regenerate in place, or delete it. Allison 0.2.0 lives in `allison-0.2.0/`. It is built from the 0.1.0 JSON plus the WTEC document, and 0.1.0 is kept for rollback.

## Measured source limits (2026-11-28)

- The original NEXIQ `.BIN`/`.EN` sources are gone. Only `Reference/Heavy duty OEM/output/coverage/` remains, and it is read-only.
- The coverage directory contains **230 `.pdx` files and 230 extracted ODX folders, but only 75 distinct ODX documents**. Hash documents and import each distinct SHA-256 document once.
- The approximately **158 anonymous numeric modules are duplicate copies of `CATENGINE.odx-d`** under numeric module IDs. They add no distinct coverage. Do not import every copy and do not guess makes from numeric IDs.
- `WTECII` and `WTECIII` contain byte-identical `AllisonWTEC.odx-d` files with identical SHA-256. Import the document once and retain both labels for provenance. It contains **243 unique DTC codes once, not 486**, and provides no WTEC II-versus-III distinction.
- ODX supplies DTC display codes, numeric codes, and PID names only. It does not supply descriptions, PID units, scaling, CAN addressing, request templates, or procedures. Text that repeats a code is not a description.
- Every new package is **tier 0**, including PID-name-only packages with zero DTCs. Tier 0 does not imply that a description exists or that ECU communication works.

## Family table

All entries have `priority: 10`, `tier: 0`, `applicability: "unverified"`, and null year bounds. Protocols are empty except Allison, which preserves `j1939` from v0.1.0. An empty protocol list is broad reference routing, not a claim of support on every bus.

`families.json` does not set `capabilities`: the generator derives `["read_dtc"]` only when DTC rows exist and otherwise derives `[]`; capability cannot be asserted in the table.

`import_make` is the single primary/component make required by `import-pdx`. The manifest's `match.makes` remains authoritative for multi-make matching.

| ID | Version | `import_make` | Manifest match: makes; region | Sources | Component make? |
|---|---|---|---|---|---|
| `allison` | **0.2.0** | Allison | Allison; heavy_duty; j1939 | v0.1.0 base + one distinct WTEC document; labels `WTECII`, `WTECIII` | yes |
| `ford` | 0.1.0 | Ford | Ford; domestic | `Ford_HCAN`, `Ford_ISO`, `Ford_SCP`, `FORD_MDX` | no |
| `gm` | 0.1.0 | General Motors | Chevrolet, GMC; domestic | `GMLAN`, `GMLAN_ABS`, `GMLAN_AIRBAG`, `GMLAN_BODY`, `GMLAN_CHASSIS`, `GMLAN_CLUSTER`, `GMLAN_HVAC`, `GMLAN_TRANS`, `GM1850` | no |
| `chrysler` | 0.1.0 | Chrysler | Dodge, Jeep, Ram; domestic | `Chrysler` | no; make mapping unverified |
| `paccar` | 0.1.0 | PACCAR | Kenworth, Peterbilt; heavy_duty | `paccar`, `PaccarBodyChassis`, `EatonPaccar_Transmission` | no |
| `volvo-mack` | 0.1.0 | Volvo | Volvo, Mack; heavy_duty | `VolvoMack`, `VolvoMackTCM`, `VolvoMackVMS`, `VolvoMackEBS` | no |
| `hino` | 0.1.0 | Hino | Hino; heavy_duty | `hino` | no |
| `isuzu` | 0.1.0 | Isuzu | Isuzu; heavy_duty | `Isuzu_KWP2K` | no |
| `international` | 0.1.0 | International | International; heavy_duty | `International`, `InternationalEx`, `InternationalExA26` | no |
| `cummins` | 0.1.0 | Cummins | Cummins; heavy_duty | `Cummins` | yes |
| `caterpillar` | 0.1.0 | Caterpillar | Caterpillar; heavy_duty | `CATELECENGINE` | yes |
| `detroit-diesel` | 0.1.0 | Detroit Diesel | Detroit Diesel; heavy_duty | `DDEC`, `DDEC6`, `DDEC6_Body` | yes |
| `mbe-engine` | 0.1.0 | MBE | MBE; heavy_duty | `MBE` | yes; manufacturer unverified |
| `psi-engine` | 0.1.0 | PsiEngine | PsiEngine; heavy_duty | `PsiEngine` | yes; manufacturer unverified |
| `bendix` | 0.1.0 | Bendix | Bendix; heavy_duty | `BENDIX_EC16`, `BENDIX_EC17`, `BENDIX_EC30`, `BENDIX_EC30T`, `BENDIX_EC60`, `BENDIX_EC60T`, `BENDIX_EC80`, `BENDIX_TABS6ADV`, `BENDIX_TPMS`, `BendixEx` | yes; **all zero DTC** |
| `wabco` | 0.1.0 | WABCO | WABCO; heavy_duty | `WABCO`, `WabcoEx`, `WabcoHabsE`, `WabcoHpbD`, `WabcoHpbE` | yes; zero DTC |
| `eaton` | 0.1.0 | Eaton | Eaton; heavy_duty | `EatonABS4`, `EatonABS5` | yes; zero DTC |
| `haldex` | 0.1.0 | Haldex | Haldex; heavy_duty | `HaldexAbs` | yes; zero DTC |
| `trw-355` | 0.1.0 | TRW | TRW; heavy_duty | `TRW_355` | yes; zero DTC |
| `wabash-abs` | 0.1.0 | Wabash | Wabash; heavy_duty | `WabashABS` | yes; zero DTC |

There is no Meritor package because no named Meritor source module was supplied. Do not rebrand another ABS module as Meritor.

### Coverage wording

The generator needs no wording beyond `families.json`:

- For ordinary families, concatenate `coverage_specific`, one space, and `coverage_note_suffixes[coverage_suffix]`.
- `with_dtcs` is for families with DTC rows.
- `zero_dtc` is for PID-name-only families. Bendix uses this suffix because **every included Bendix module has zero DTC rows**.
- Allison has a complete `coverage_note` because it retains v0.1.0 descriptions and adds the single measured 243-code WTEC document.

### Component catalog entries

`component_make: true` means the supplier/source-labelled make is absent from the normal vehicle catalog and needs package `vehicles.json` entries. `families.json` carries the complete entry text: null year/engine, no invented ECU IDs, heavy-duty region, and a source note saying the entry is a component family, not an OEM vehicle application.

These entries do not establish host-vehicle fitment. A Freightliner with a Cummins engine does not match the Cummins package merely because of its engine; current matching checks `VehicleProfile.Make`, not installed components. Selecting a component model such as Bendix EC30 or Allison WTEC II also does not filter the merged package because model is not a match rule.

## Matching and merge decisions

### Allison: fold into v0.2.0, do not split

Keep one `allison` package. A separate higher-priority `allison-wtec` would hide Gen 3/4 data; a lower-priority one would never be selected while v0.1.0 matches. `PackageOemModuleSet` selects one match by priority, version, then package ID, and there is no model match rule to route WTEC separately.

For v0.2.0:

1. Start with the v0.1.0 JSON content, preserving every Gen 3/4 row and non-null description.
2. Import the identical WTEC document **once**, retaining `WTECII` and `WTECIII` as provenance labels.
3. Add the measured **243 unique DTC codes once**, not two 243-code sets. Do not claim an II/III distinction from this data.
4. Write a new `allison-0.2.0/` source tree and regenerate its manifest and hashes. Never overwrite `allison/` or copy its old `.gseoem` into the new source.
5. Do not rerun `make_allison.py`; the original BIN/EN inputs are gone. Do not replace v0.1.0 content with PDX-only Gen 3/4 imports.

### Ford: one package

Merge HCAN, ISO, SCP, and MDX. Those labels do not map safely one-to-one to the app's protocol enum. Unknown profile protocols pass protocol-constrained packages, and separate same-make Ford packages could shadow one another under first-match selection.

The resulting make-level rule deliberately over-matches: an F-150, passenger car, Transit, and Super Duty all select the same reference package. GM, Chrysler, PACCAR, Volvo/Mack, and International have analogous limits documented in their `basis` and coverage text. The Volvo/Mack `heavy_duty` region rule is required to exclude the European passenger-car Volvo catalog.

### Collision handling

- Report per-source counts, distinct-document counts, unique merged counts, deduplicates, and conflicts. Never advertise a sum of source counts as a unique package count.
- Deduplicate identical display-code/numeric-code rows and join source provenance.
- If one display code has conflicting numeric codes, retain the real display code once, set `numeric_code: null`, and report every source value. Never silently choose, suffix a display code, or derive SPN/FMI.
- A null WTEC description must not erase an Allison v0.1.0 description. For collisions with base rows, retain the base row, append both WTEC labels to provenance, and keep numeric code null unless the base already has that exact sourced value. Do not apply WTEC numeric mappings to Gen 3/4 by inference.
- Deduplicate exact PID ID/name pairs with joined provenance. Report same-ID/different-name collisions and retain them with deterministic source-scoped internal IDs if needed.
- Unknown descriptions, units, scaling, addresses, requests, services, procedures, and safety warnings remain null/empty or `TODO: needs spec from manual`.

## Exclusions

| Modules | Reason |
|---|---|
| `OBDII`, `OBDIIEx` | ADR-015 section 5a: SAE J1979 modes belong to the built-in OBD II engine, never a package. |
| `AutoID`, `CEC1`, `DemoApp`, `Gen5`, `Momentum`, `Agility`, `HDS_J1708`, `HDS_J1939` | Generic, utility, demo, or transport modules with no defensible OEM family mapping in this slice. |
| Approximately 158 anonymous numeric modules, including `800023000000`, `820023000A00`, `C00023000A00`, `C20075000C00`, `D30081000A00`, `D40042000D00`, `D80085000A00`, `8A0027000000`, `8B0032000000` | Measured duplicate copies of `CATENGINE.odx-d` under numeric IDs. They add no distinct coverage; do not import the duplicates or guess makes from numeric IDs. |
| `GMALDL`, `HummerGen1`, `NavistarDLB`, `NavistarMaxxForce` | Zero DTCs and zero PID names. Generate no standalone package and do not present the names as covered. |
| Meritor | No named Meritor source exists in the supplied inventory. |

`EatonPaccar_Transmission` is not excluded; it belongs to `paccar`, not `eaton`.

## Regeneration

From the repository root, generate the batch with:

```text
cd tools/oem-packager
python -m oem_packager generate-families --families ../../data/oem-packages/families.json
```

Options are `--coverage-root <dir>` (defaults to the Reference coverage folder), `--only <id>[,<id>]`, `--out-root <dir>`, and `--json`. Paths in `families.json` resolve relative to the repository root. The generator writes one folder per family containing `manifest.json`, `ecus.json`, `dtcs.json`, `pids.json`, `services.json`, `vehicles.json`, `import_report.json`, `COVERAGE.md`, and `<id>-<version>.gseoem`.

The underlying developer-side commands, run from `tools/oem-packager`, are:

```text
python -m oem_packager import-pdx --pdx <file.pdx|dir> [--pdx ...] --id <id> --name <name> --version <semver> --make <import_make> [--protocol <name>] --out <dir>
python -m oem_packager build --src <dir> --out <file.gseoem>
python -m oem_packager validate <file.gseoem|dir> --json
```

`--make` is required for `import-pdx`; use the table's `import_make`, then make the generated manifest's `match.makes` match the authoritative table. Use each family's exact `vehicle_entries` rather than an importer-invented default vehicle application.

Before importing, hash the extracted ODX documents and select each distinct document once. In particular, do not import the approximately 158 duplicate numeric CAT folders individually, and import only one of the identical WTEC documents while preserving both source labels.

Allison is the additive v0.1.0-base exception described above. Ordinary new families use `data/oem-packages/<id>/` as their output source directory; Allison uses `data/oem-packages/allison-0.2.0/`.

### Generated-file size cap

Generated JSON has a **16 MiB per-file cap** (16,777,216 bytes). A combined `pids.json` for all 230 modules is about 18 MB and is still refused. Per-family output is expected to fit; the largest measured family source, `VolvoMackVMS` with 6,030 PIDs, builds and validates.

If a future family exceeds the cap, stop and split it along a real matchable boundary. Never silently truncate rows, and do not create overlapping same-make packages that first-match selection would shadow.

### Validation

From the repository root, validate this decision table with:

```text
python -m json.tool data/oem-packages/families.json
```

After generation, run `validate` on every source directory/artifact and have the loader/store tests plus simulator selection checks run before treating the packages as usable. Tier 0 makes no real-hardware communication claim.
