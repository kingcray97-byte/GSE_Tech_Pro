# OEM package release notes

## 2026-12-09 - One Allison folder

- `allison-0.2.0/` (the current package, 0.6.0) is now `allison/`. The folder name had stayed at 0.2.0 while the version moved on.
- Allison 0.1.0 is no longer shipped. Its tree moved to `tools/oem-packager/base/allison-0.1.0/`, where it is the packager's Allison base and the older version some tests install. Tablets that already have 0.1.0 keep it for roll back.
- No package content changed: allison 0.6.0 is byte-identical.

## 2026-12-09 - Cummins 0.6.0: INSITE write records (documentation only)

- Added 992 coding, 235 actuator and 136 reset records from the INSITE 8.8 extraction; format 2. None can be sent to a vehicle (loader: documentation only; real-hardware writes need ADR-017).
- 1,308 need Cummins security access; 147 are emissions-related and never executed.
- New shared safety warning `sw-engine-state-change` (INSITE engine safety gate). The 76 NEXIQ procedures without safety warnings now carry the shared engine warnings.
- DTCs, PIDs, ECU addressing and tier (1) unchanged.

## 2026-12-09 - Vendor service-tool extractions merged (8 packages)

- isuzu 0.5.0 (Isuzu IDSS II): 6,108 DTCs, 6,906 PIDs, 378 ECUs, 95 vehicles.
- hino 0.5.0 (HinoDX2): 5,058 DTCs, 9,775 PIDs.
- international 0.5.0 (Navistar ServiceMaxx + MasterDiagnostics 32): 4,062 DTCs, 3,923 PIDs, 56 engine applications.
- eaton 0.5.0 (Eaton ServiceRanger 3): 643 DTCs, 231 PIDs.
- paccar 0.5.0 (PACCAR VPD): 2,242 DTCs, 6,307 PIDs, 88 ECUs with the stated UDS CAN ids.
- bendix 0.5.0 (Bendix ACom): 315 `Bendix SID s FMI f` rows.
- allison 0.6.0 (Allison DOC): 687 DTCs, 1,340 PIDs; manual text cited by manual and page.
- A code with different meanings in different modules lists each one. Existing text is kept. Coding, actuator, reset, write and programming content is not included.
- caterpillar 0.5.0 (Cat ET): 379 DTCs (`SPN s FMI f` and `Cat CID c FMI f`) from the public catengine.info cross-reference; rule 5 waived by the owner for this internal package. The 2 column-interleaved rows are dropped; their codes have clean rows.
- Not merged: Freightliner ServiceLink (generic J1587 catalogue only).

## 2026-12-09 - Cummins 0.5.0: INSITE 8.8 extraction merged

- Added 3,003 DTC rows from the Cummins FIS service manuals (1,398 `SPN s FMI f` rows and 1,605 `Cummins FC <code>` rows), each with title, lamp, reason and manual sections, cited by manual and page. 430 codes have more than one meaning across modules; their rows list each meaning.
- Added 7,407 INSITE DIDs (2,316 with confirmed scale/offset, 817 enumerations) and 4,034 live-data token names as PIDs: 22,126 PIDs in total.
- Added the 52 INSITE module variants as ECUs (no CAN addressing published) and 364 engine programmes as component-level vehicle entries.
- Not included: coding, actuator and reset DIDs, write services and special-feature state machines.

## 2026-12-09 - NEXIQ eTechnician 26.1.1 extraction merged (rebuild)

- Rebuilt every family with `oem_packager.release` (additive merge of `output/nexiq-odx/data` into the 0.3.0/0.4.0 trees; existing non-null rows always win).
- The 0.3.0 artifacts in the earlier drop did not contain the merged rows; these builds do. Checksums in `CHECKSUMS.sha256` and `RELEASE.json` match the files in this folder.
- Versions: allison 0.5.0, volvo-mack 0.5.0, remaining families 0.4.0. `allison` 0.1.0 is retained unchanged for rollback.
- Merged PIDs carry humanized names; units come only from the source name suffix, with no scaling. Merged ECUs carry the measured CAN/J1939 addressing. No vehicle fitment is claimed.
- gm has 2,949 package entries; the app loader entry limit is raised to 5,000 to match the packager.

## 2026-12-06 - NEXIQ eTechnician 26.1.1 merge

- Merged the 26.1.1 extraction into every family: DTC text/codes, live-data definitions, and ECU addressing.
- Added external vendor DTC support; WABCO keeps its 1,761 Meritor WABCO J1939 rows and adds the extracted WABCO code-tip rows.
- Raised package limits: generated JSON 64 MiB, entry 64 MiB, total 256 MiB, entries 5,000.
- Added format-2 `topology.json` networks and `procedures/<id>.json` OEM procedures.
- Versions: allison 0.4.0, volvo-mack 0.4.0, remaining families 0.3.0.
- `allison` 0.1.0 is retained unchanged for rollback.

Known compatibility note: the legacy reader limits (8 MiB per entry, 32 MiB total, 200 entries) are too small for ford, gm, volvo-mack, bendix and isuzu. The reader must use the raised limits before these packages can load.
