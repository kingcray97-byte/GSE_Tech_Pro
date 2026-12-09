# OEM package family decisions

`families.json` is the decision table for the Phase 11 slice-2 batch generator. It defines package identity, importer make, manifest match rules, source modules, component catalog entries, merge policy, exclusions, and coverage wording. It does **not** assert verified vehicle fitment.

Generate the batch with the command under [Regeneration](#regeneration). The original batch is tier 0; the 26.1.1 merged packages compute tier from content (0-2).

`allison/` holds the one shipped Allison package (0.6.0). Its base, **Allison v0.1.0, is immutable** and lives in `tools/oem-packager/base/allison-0.1.0/` (developer-side, never shipped): the packager builds Allison from that JSON plus the WTEC document and later merges. Do not edit or regenerate the base in place; `make_allison.py` writes only there. Older tablets that installed 0.1.0 still keep it for roll back in their own store.

## Measured source limits (2026-11-28)

- The original NEXIQ `.BIN`/`.EN` sources are gone. Only `Reference/Heavy duty OEM/output/coverage/` remains, and it is read-only.
- The coverage directory contains **230 `.pdx` files and 230 extracted ODX folders, but only 75 distinct ODX documents**. Hash documents and import each distinct SHA-256 document once.
- The approximately **158 anonymous numeric modules are duplicate copies of `CATENGINE.odx-d`** under numeric module IDs. They add no distinct coverage. Do not import every copy and do not guess makes from numeric IDs.
- The 26.1.1 `WTECII` and `WTECIII` documents are distinct and each is imported once. Earlier coverage had byte-identical `AllisonWTEC.odx-d` files; that equivalence is no longer asserted for the new extraction.
- ODX supplies DTC display codes, numeric codes, and PID names only. It does not supply descriptions, PID units, scaling, CAN addressing, request templates, or procedures. Text that repeats a code is not a description.
- The original packages were **tier 0**, including PID-name-only packages with zero DTCs. The 26.1.1 merge adds units and addressing where measured, so some merged packages compute tier 1 or 2. No tier implies verified ECU communication or fitment.

## Family table

All entries have `priority: 10`, `tier: 0`, `applicability: "unverified"`, and null year bounds. Protocols are empty except Allison, which preserves `j1939` from v0.1.0. An empty protocol list is broad reference routing, not a claim of support on every bus.

`families.json` does not set `capabilities`: the generator derives `["read_dtc"]` only when DTC rows exist and otherwise derives `[]`; capability cannot be asserted in the table.

`import_make` is the single primary/component make required by `import-pdx`. The manifest's `match.makes` remains authoritative for multi-make matching.

| ID | Version | `import_make` | Manifest match: makes; region | Sources | Component make? |
|---|---|---|---|---|---|
| `allison` | **0.6.0** | Allison | Allison; heavy_duty; j1939 | v0.1.0 base + distinct WTECII/WTECIII documents + Allison DOC manual text | yes |
| `ford` | 0.4.0 | Ford | Ford; domestic | `Ford_HCAN`, `Ford_ISO`, `Ford_SCP`, `FORD_MDX` | no |
| `gm` | 0.4.0 | General Motors | Chevrolet, GMC; domestic | `GMLAN`, `GMLAN_ABS`, `GMLAN_AIRBAG`, `GMLAN_BODY`, `GMLAN_CHASSIS`, `GMLAN_CLUSTER`, `GMLAN_HVAC`, `GMLAN_TRANS`, `GM1850` | no |
| `chrysler` | 0.4.0 | Chrysler | Dodge, Jeep, Ram; domestic | `Chrysler` | no; make mapping unverified |
| `paccar` | 0.5.0 | PACCAR | Kenworth, Peterbilt; heavy_duty | `paccar`, `PaccarBodyChassis`, `EatonPaccar_Transmission` + PACCAR VPD | no |
| `volvo-mack` | **0.5.0** | Volvo | Volvo, Mack; heavy_duty | `VolvoMack`, `VolvoMackTCM`, `VolvoMackVMS`, `VolvoMackEBS` | no |
| `hino` | 0.5.0 | Hino | Hino; heavy_duty | `hino` + HinoDX2 | no |
| `isuzu` | 0.5.0 | Isuzu | Isuzu; heavy_duty | `Isuzu_KWP2K` + Isuzu IDSS II | no |
| `international` | 0.5.0 | International | International; heavy_duty | `International`, `InternationalEx`, `InternationalExA26` + ServiceMaxx, MasterDiagnostics 32 | no |
| `cummins` | **0.6.0** | Cummins | Cummins; heavy_duty | `Cummins` + Cummins INSITE 8.8 extraction (format 2: documentation-only coding/actuator/reset records) | yes |
| `caterpillar` | 0.5.0 | Caterpillar | Caterpillar; heavy_duty | `CATELECENGINE` + Cat ET (catengine.info cross-reference) | yes |
| `detroit-diesel` | 0.4.0 | Detroit Diesel | Detroit Diesel; heavy_duty | `DDEC`, `DDEC6`, `DDEC6_Body` | yes |
| `mbe-engine` | 0.4.0 | MBE | MBE; heavy_duty | `MBE` | yes; manufacturer unverified |
| `psi-engine` | 0.4.0 | PsiEngine | PsiEngine; heavy_duty | `PsiEngine` | yes; manufacturer unverified |
| `bendix` | 0.5.0 | Bendix | Bendix; heavy_duty | `BENDIX_EC16`, `BENDIX_EC17`, `BENDIX_EC30`, `BENDIX_EC30T`, `BENDIX_EC60`, `BENDIX_EC60T`, `BENDIX_EC80`, `BENDIX_TABS6ADV`, `BENDIX_TPMS`, `BendixEx` + Bendix ACom (0.5.0) | yes; ACom fault text keyed `Bendix SID s FMI f` |
| `wabco` | 0.4.0 | WABCO | WABCO; heavy_duty | `WABCO`, `WabcoEx`, `WabcoHabsE`, `WabcoHpbD`, `WabcoHpbE` | yes; ODX + vendor J1939 DTC database applied |
| `eaton` | 0.5.0 | Eaton | Eaton; heavy_duty | `EatonABS4`, `EatonABS5` + Eaton ServiceRanger 3 | yes |
| `haldex` | 0.4.0 | Haldex | Haldex; heavy_duty | `HaldexAbs` | yes; zero DTC |
| `trw-355` | 0.4.0 | TRW | TRW; heavy_duty | `TRW_355` | yes; zero DTC |
| `wabash-abs` | 0.4.0 | Wabash | Wabash; heavy_duty | `WabashABS` | yes; zero DTC |

There is no Meritor package because no named Meritor source module was supplied. Do not rebrand another ABS module as Meritor.

### Coverage wording

The generator needs no wording beyond `families.json`:

- For ordinary families, concatenate `coverage_specific`, one space, and `coverage_note_suffixes[coverage_suffix]`.
- `with_dtcs` is for families with DTC rows.
- `zero_dtc` is for PID-name-only families. Bendix uses this suffix because **every included Bendix module has zero DTC rows**.
- `vendor_dtc` is for `wabco`: the ODX sources have zero DTC rows, so DTC text comes from the installed Meritor WABCO J1939 database. The manifest uses the family's complete `coverage_note`; the suffix supplies the limitation text.
- Allison has a complete `coverage_note` because it retains v0.1.0 descriptions and adds the single measured 243-code WTEC document.

### Component catalog entries

`component_make: true` means the supplier/source-labelled make is absent from the normal vehicle catalog and needs package `vehicles.json` entries. `families.json` carries the complete entry text: null year/engine, no invented ECU IDs, heavy-duty region, and a source note saying the entry is a component family, not an OEM vehicle application.

These entries do not establish host-vehicle fitment. A Freightliner with a Cummins engine does not match the Cummins package merely because of its engine; current matching checks `VehicleProfile.Make`, not installed components. Selecting a component model such as Bendix EC30 or Allison WTEC II also does not filter the merged package because model is not a match rule.

## Matching and merge decisions

### Allison: fold into v0.2.0, do not split

Keep one `allison` package. A separate higher-priority `allison-wtec` would hide Gen 3/4 data; a lower-priority one would never be selected while v0.1.0 matches. `PackageOemModuleSet` selects one match by priority, version, then package ID, and there is no model match rule to route WTEC separately.

For v0.2.0:

1. Start with the v0.1.0 JSON content, preserving every Gen 3/4 row and non-null description.
2. Import the distinct WTECII and WTECIII documents independently; do not assert a II-versus-III equivalence the source no longer provides.
3. Add the measured **243 unique DTC codes once**, not two 243-code sets. Do not claim an II/III distinction from this data.
4. Write the `allison/` source tree and regenerate its manifest and hashes. Never overwrite the base in `tools/oem-packager/base/allison-0.1.0/` or copy its old `.gseoem` into the new source.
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

## Web-sourced DTC descriptions (2026-12-05)

Public DTC reference sites were used only to fill null `description` and `system` fields; no ODX value was overwritten. Every filled row records the exact site and URL in its `source` field. Generic codes (P0/P2, B0, C0, U0) use the universal definition; manufacturer-specific codes use the matching make page and are never borrowed from another make.

- Allowed sources: troublecodes.net, obd-codes.com, carscounsel.com, ross-tech.com, carcodefinder.com, wholefleet.ca, dieselfuelinjectionrepair.com, bigrigfaults.com.
- Ross-Tech is VW/Audi-specific and no VW/Audi package exists here, so it contributed no rows.
- The 2026-12-05 follow-up added wholefleet.ca's Hino fault-code list, filling **12** Hino-specific descriptions (P1132, P1133, P1142, P1143, P1211, P1212, P1214, P1215, P1601, P1681, P1682, U1001). The three diesel/truck pages supplied no safe rows: the Cummins list uses Cummins fault numbers (the `cummins/` package had no DTC rows then; 0.5.0 adds Cummins fault codes from INSITE), bigrigfaults.com is SPN/FMI-only (no display-code crosswalk), and the diesel-fuel list's overlapping codes are Ford/Duramax/VP44 definitions that already exist in the matching make package and would be wrong on other makes.
- `system` is derived from the standard code class letter (P=powertrain, B=body, C=chassis, U=network).
- `severity`, `spn`, `fmi`, and `protocol` remain null because the cited sites do not supply them.
- The immutable `allison/` v0.1.0 base was not modified. Allison 0.2.0 WTEC `D*` codes have no public source and remain null.

Data and command:

```text
cd tools/oem-packager
python -m oem_packager apply-dtc-web --root ../../oem-packages \
  --families ../../oem-packages/families.json --data data/dtc_web_descriptions.json
```

Run it after `generate-families`; it fills only null fields, updates the import report and `COVERAGE.md`, and rebuilds each archive.

## Vendor DTC data: Meritor WABCO (2026-12-05)

The five WABCO ODX modules supply 329 PID names and **zero** DTC rows. The installed Meritor WABCO J1939 Diagnostics tool ships a Jet/Access fault-code reference at `C:\Program Files (x86)\WABCO\WINNT\Support\MerWabJ1939.mdb`:

| Table | Rows | Meaning |
|---|---|---|
| `SPNtoDescription` | 1,644 | SPN number, optional `SPN_Type`, vendor text |
| `FMITable` | 27 | `SPN_Type` + FMI number to failure-mode text |

The vendor program (`J1939_Diag.exe`) resolves a DM1 fault by reading the SPN row and then, only when that row carries a non-NULL `SPN_Type`, looking up the FMI text. The package importer mirrors that lookup:

- one plain `SPN <n>` row per distinct SPN (`fmi: null`) from `SPNtoDescription`;
- one `SPN <n> FMI <m>` row per FMI that `FMITable` defines for the SPN's `SPN_Type`;
- `spn`/`fmi` set as integers, `protocol: "j1939"`, `description` from the vendor text (SPN+FMI text combined for FMI rows);
- `severity`, `system` and `numeric_code` remain null; the database does not supply them.

This yields **1,761 rows** (1,638 plain SPN + 123 SPN+FMI). The database also contains standard J1939 SPNs used by the tool; they are retained as source-labelled reference rows rather than filtered by guesswork. Four SPNs (98, 246, 1438, 1439) carry two different `SPN_Type`-NULL descriptions; both are joined in the plain row and reported under `conflicts_left_null`. `SPN 48` and `SPN 59` have a generic NULL-type row plus a WABCO `SPN_Type` row; the plain row keeps the generic text and the typed text is used for the FMI rows.

The normalized dataset is committed at `tools/oem-packager/oem_packager/data/wabco_j1939_dtc.json`. The `wabco` family declares it as `external_dtc` in `families.json`, so `generate-families` applies it automatically; no separate post-step is required. Re-extract it (Windows, 32-bit Access driver) with:

```text
cd tools/oem-packager
python extract_wabco_dtc.py
```

## Exclusions

| Modules | Reason |
|---|---|
| `OBDII`, `OBDIIEx` | ADR-015 section 5a: SAE J1979 modes belong to the built-in OBD II engine, never a package. |
| `AutoID`, `CEC1`, `DemoApp`, `Gen5`, `Momentum`, `Agility`, `HDS_J1708`, `HDS_J1939` | Generic, utility, demo, or transport modules with no defensible OEM family mapping in this slice. |
| Approximately 158 anonymous numeric modules, including `800023000000`, `820023000A00`, `C00023000A00`, `C20075000C00`, `D30081000A00`, `D40042000D00`, `D80085000A00`, `8A0027000000`, `8B0032000000` | Measured duplicate copies of `CATENGINE.odx-d` under numeric IDs. They add no distinct coverage; do not import the duplicates or guess makes from numeric IDs. |
| `GMALDL`, `HummerGen1`, `NavistarDLB`, `NavistarMaxxForce` | Zero DTCs and zero PID names. Generate no standalone package and do not present the names as covered. |
| Meritor | No named Meritor source exists in the supplied inventory. |

`EatonPaccar_Transmission` is not excluded; it belongs to `paccar`, not `eaton`.

## Release pipeline (additive)

Do **not** use `generate-families` to refresh the promoted 26.1.1 packages; it rebuilds from one coverage folder and can drop rows. Use the additive release path:

```text
cd tools
python -m oem_packager.release --packages ../oem-packages --data ../output/nexiq-odx/data --out ../output/oem-packages-release --only volvo-mack
python -m oem_packager.release ... --promote
```

The release command merges extraction JSON, builds and validates every selected family, writes `RELEASE.json` / `CHANGELOG.md`, and with `--promote` backs up `oem-packages`, replaces only the selected family folders, and updates `families.json` versions.

## Regeneration

**Important:** the promoted `oem-packages` trees are the merged 26.1.1 packages. Running `generate-families` again rebuilds them from the selected coverage folder and can replace merged rows (for example, Volvo/Mack DTCs that the new ODX no longer carries). Use `tools/oem_packager/merge_extraction.py` for an additive merge, or keep a backup before regenerating.

**Note:** The OEM package generator lives in `tools/oem-packager` (`oem_packager` module). Generated packages live in `data/oem-packages/`; the commands below use paths relative to the repository root.

From the repository root, generate the batch with:

```text
cd tools
python -m oem_packager generate-families --families ../oem-packages/families.json
```

Options are `--coverage-root <dir>` (defaults to the Reference coverage folder), `--only <id>[,<id>]`, `--out-root <dir>`, and `--json`. Paths in `families.json` resolve relative to the repository root. The generator writes one folder per family containing `manifest.json`, `ecus.json`, `dtcs.json`, `pids.json`, `services.json`, `vehicles.json`, `import_report.json`, `COVERAGE.md`, and `<id>-<version>.gseoem`.

The underlying developer-side commands, run from `tools`, are:

```text
python -m oem_packager import-pdx --pdx <file.pdx|dir> [--pdx ...] --id <id> --name <name> --version <semver> --make <import_make> [--protocol <name>] --out <dir>
python -m oem_packager build --src <dir> --out <file.gseoem>
python -m oem_packager validate <file.gseoem|dir> --json
```

`--make` is required for `import-pdx`; use the table's `import_make`, then make the generated manifest's `match.makes` match the authoritative table. Use each family's exact `vehicle_entries` rather than an importer-invented default vehicle application.

Before importing, hash the extracted ODX documents and select each distinct document once. In particular, do not import the approximately 158 duplicate numeric CAT folders individually; WTECII and WTECIII are now distinct and each is imported once.

Allison is the additive v0.1.0-base exception described above. Every family, Allison included, uses `data/oem-packages/<id>/` as its output source directory; only Allison also reads a base from `tools/oem-packager/base/`.

### Cummins INSITE merge

`cummins` 0.5.0 adds a Cummins INSITE 8.8 extraction (`tools/insite-odx` output) on top of the 0.4.0 tree. From `tools/oem-packager`:

```text
python -m oem_packager.insite --insite <E-tech>/output/insite-odx --package ../../data/oem-packages/cummins --out out/cummins-insite
```

It adds FIS service-manual fault text as `SPN s FMI f` and `Cummins FC <code>` rows (cited by manual and page), INSITE measurement/identification DIDs and live-data tokens as PIDs, the 52 module variants as unaddressed ECUs, and the engine programmes as component-level vehicle entries. Cummins reuses fault numbers across modules, so a code with several meanings lists them all. FIS navigation pages and rows whose page number differs from their code are dropped. DID scale/offset is written only when the raw width, sign, resolution and range agree. Coding, actuator, reset and write services are not included.

`cummins` 0.6.0 adds the INSITE coding, actuator and reset records as documentation only (see `cummins/COVERAGE.md`):

```text
python -m oem_packager.insite_writes --insite <insite-odx> --package ../../data/oem-packages/cummins --out out/cummins-writes
```

### Vendor service-tool merges

`allison` 0.6.0, `bendix`, `caterpillar`, `eaton`, `hino`, `international`, `isuzu` and `paccar` 0.5.0 add the vendor service-tool extractions in `<E-tech>/output` on top of the previous trees. From `tools/oem-packager`:

```text
python -m oem_packager.vendor_tools --root <E-tech>/output --out out/vendor-tools [--only isuzu,hino]
```

| Package | Extraction | Added |
|---|---|---|
| `isuzu` | `idss-odx` (Isuzu IDSS II) | Per-module DTC text, parameters (scale/offset from plain linear equations only, single-value enumerations), 376 modules as ECUs (CAN ids only for ISO 15765 modules), Isuzu vehicle selections |
| `hino` | `hino-odx` (HinoDX2) | English DTC names and explanations, PID signals (LSB/offset only for linear conversion methods 1 and 4, enumerations) |
| `international` | `servicemaxx-odx`, `navistar-md-odx` | J1939/J1587/KWP fault catalogue (`MID m PID p FMI f` for J1708), per-engine live data with stated resolution, 3BX/DLC/DLCII flash codes as `Navistar flash code <n>`, engine applications |
| `eaton` | `serviceranger3-odx` | `Eaton FC <n>` flash codes and `SPN s FMI f` rows joined by Eaton, data-monitor parameters with stated factor/offset |
| `paccar` | `paccar-vpd` | Body/cab `SPN s FMI f` DTC text, 84 ECU variants with the stated UDS CAN ids, parameter and gauge names (no request template) |
| `bendix` | `bendix-odx` | Per-controller ACom fault text keyed `Bendix SID s FMI f` |
| `allison` | `allison-doc` | Troubleshooting-manual DTC text cited by manual and page, live-parameter names |
| `caterpillar` | `caterpillar-odx` (Cat ET) | `SPN s FMI f` and `Cat CID c FMI f` rows from the public catengine.info cross-reference (MID 036/094), each listing its mapped codes and the named troubleshooting test. Not a Cat manual and no engine model stated (rule 5 waived by the owner for this internal package). The 2 rows whose PDF-table columns ran together are dropped; every code in them has its own clean row |

A code with different meanings in different modules gets one row that lists each meaning with its modules. Existing text is kept; only empty fields are filled. Coding, actuator, reset, write and programming content is not included. Not merged: `servicelink-odx` (generic SAE J1587 catalogue only, and there is no Freightliner package).

### Generated-file size cap

Generated JSON now uses a **64 MiB per-file cap** (67,108,864 bytes), overridden from the original 8 MiB for the 26.1.1 extraction. The package builder/reader caps are also 64 MiB per entry and 256 MiB total by default. All three can be overridden with `OEM_MAX_GENERATED_JSON_BYTES`, `OEM_MAX_ENTRY_BYTES`, and `OEM_MAX_TOTAL_BYTES` (or `OEM_MAX_MODULE_BYTES` for one ODX-D input).

The larger cap keeps the full merged `pids.json` for Ford and Volvo/Mack instead of refusing or truncating the family. If a future family exceeds 64 MiB, stop and split it along a real matchable boundary. Never silently truncate rows, and do not create overlapping same-make packages that first-match selection would shadow.

### External DTC supplements

A family may declare `external_dtc` with a normalized JSON path and format. `generate-families` merges those rows by display code after the ODX import: ODX non-null values win, vendor rows fill missing text/numeric/SPN/FMI fields, and vendor-only codes are appended with their source. The WABCO supplement is committed at `tools/oem-packager/oem_packager/data/wabco_j1939_dtc.json` (1,761 vendor rows).

### Validation

From the repository root, validate this decision table with:

```text
python -m json.tool data/oem-packages/families.json
```

After generation, run `validate` on every source directory/artifact and have the loader/store tests plus simulator selection checks run before treating the packages as usable. Tier is computed from content and makes no real-hardware communication claim.
