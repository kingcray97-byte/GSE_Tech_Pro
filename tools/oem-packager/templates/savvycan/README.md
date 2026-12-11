# SavvyCAN capture template (developer side)

Use this folder to record what an aftermarket scan tool reads from a vehicle, so the gaps in an OEM package (ECU
addresses, units, scaling, DTC text) can be filled with evidence. Copy the whole folder, rename it to the package id,
and fill it in. `_example/` shows one filled-in session built only from published standards (SAE J1979, ISO 15765-4,
ISO 14229). Delete it from your copy.

Commands (run from `tools/oem-packager`):

```
python -m oem_packager gaps --tree <tree> [--find <text>]                     # what the package is missing
python -m oem_packager gaps --tree <tree> --find <text> --write-staging <dir> # copy this template, pre-filled with those rows
python -m oem_packager import-savvycan --staging <dir> --into <tree>          # add the captured values to the package tree
python -m oem_packager import-savvycan --staging <dir> --out <new tree>       # or start a new package from package.json
python -m oem_packager import-dbc --dbc <file.dbc> --into <tree> [--transmitter NODE=ECU_ID]   # broadcast messages
python -m oem_packager build --src <tree> --out <tree>/<id>-<version>.gseoem
```

`import-savvycan` fills only values the tree does not have yet. A captured value that differs from the tree is
listed as a conflict and the tree value is kept, unless you pass `--overwrite`. Running it again on the same
folder changes nothing. The report goes to the tree's `import_report.json` under `savvycan_imports`.
Use `--find` with `--write-staging`: without it every gap is pre-filled (Cummins alone has about 22,000 PIDs).

Nothing here ships. Captures stay on the developer machine; only the derived package JSON goes to `data/oem-packages/`.

## Setup

```
scan tool ──┐
            ├─ BBfly-B6 OBD2 splitter ── vehicle OBD2 port
J2534 VCI ──┘
   └─ laptop running SavvyCAN (listen only)
```

1. Connect the VCI to the splitter's second port and to the laptop.
2. In SavvyCAN, open the VCI's connection in **listen-only** mode at the bus bitrate (usually 500 kbit/s on the
   high-speed CAN pins 6 and 14). A listener that transmits or ACKs on the wrong bitrate can disturb the bus.
3. First check that SavvyCAN can open your J2534 VCI at all. If it cannot, record with the GSE Tech Pro app's own
   listen-only CAN monitor instead (PLAN 10C.2, exports `.asc` and CSV); the importer will accept `.asc` as well.
4. Only CAN traffic is captured. Vehicles whose scan tool talks over K-line or J1850 will show nothing.

## Capturing a session

1. Start the SavvyCAN capture **before** opening the scan tool screen.
2. Open one screen at a time (live data, read codes, one actuator test).
3. When the scan tool shows a value you want, hold it steady for 2-3 s, write down the SavvyCAN time, and take a
   photo of the scan tool screen.
4. Capture each data item at **two or more different values** (for example idle and 2000 rpm). One reading cannot
   prove a scale and offset.
5. Stop and save the capture as SavvyCAN CSV to `captures/<session_id>.csv` (header
   `Time Stamp,ID,Extended,Dir,Bus,LEN,D1..D8`). If your export has a different header, keep it as it is and note
   it in `sessions.csv`. The importer also reads the GSE Tech Pro app's own `.asc` and CSV exports. A capture the
   app marked as simulated is refused.

## Files

| File | One row per | Feeds | Notes |
|---|---|---|---|
| `package.json` | package | `manifest.json` | id is lowercase `^[a-z0-9][a-z0-9._-]{0,63}$`, version is SemVer. Tier, capabilities and file hashes are computed by the importer, never typed. |
| `vehicles.csv` | vehicle | `vehicles.json` | `vin_last8` only, never a full VIN. `ecu_ids` separated by `;`. `region` is `domestic`, `asian`, `european` or `heavy_duty`; blank only when the package matches one region. |
| `sessions.csv` | capture | `import_report.json` | `bitrate` in bit/s, `id_format` 11 or 29, `menu_path` is where you were in the scan tool. |
| `captures/` | session | evidence | One CSV per session, named `<session_id>.csv`. |
| `screens/` | photo | evidence | `<session_id>_<time_s>.jpg`. |
| `ecus.csv` | ECU | `ecus.json` | `ecu_id` matches `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`. CAN ids in hex (`0x7E0`, `0x18DA10F1`), up to `0x1FFFFFFF`. `source_address`/`target_address` (0-255) only for 29-bit/J1939. |
| `data_items.csv` | value the tool reads | `pids.json` | `service` and `identifier` in hex (`0x01`/`0x0C`, `0x22`/`0xF40C`). `byte_start` counts from the first data byte after the service and identifier echo, starting at 0. `byte_order` is `big` or `little`. `scaling_kind` is `linear`, `enumeration`, `bitfield` or `string`. |
| `observations.csv` | reading | scaling proof | `time_s` is the SavvyCAN time in seconds. `raw_hex` is optional; the importer can take it from the capture. `displayed_value` exactly as the tool showed it. |
| `enums/<pid_id>.csv` | raw value | `enum_values` | Needed when `scaling_kind` is `enumeration`. Copy `enums/PID_ID.csv` and rename it. |
| `bits/<pid_id>.csv` | bit | `bits` | Needed when `scaling_kind` is `bitfield`. Bits 0-63. |
| `dtcs.csv` | DTC | `dtcs.json` | `numeric_code_hex` as sent on the bus. `description_on_tool` copied exactly. `severity_on_tool` only if the tool shows one. |
| `services.csv` | command the tool sends | `services.json` | Optional. `service_id` is `uds.0xNN` or `obd2.<name>`. |
| `onboard_tests.csv` | existing actuator or reset | `actuators.json`, `resets.json` | Fills the identifier an onboard test needs to run. `file` is `actuators` or `resets`, `record_id` is the id from `gaps`. Give `did` (io_control, did_write), `routine_id` (routine) or `reset_type` (ecu_reset), and `data_hex` for a DID write. The record's confidence becomes `observed`. |

## Evidence rules (AGENTS.md rule 5)

- **Every row needs `evidence`:** session and time range in the capture, for example `S01@12.000-12.012`. Separate
  several with `; `. A standard can also be evidence when it is the real source (`ISO 15765-4 pairs 0x7E0 with
  0x7E8`). A row without evidence is imported as null or `TODO: needs spec from manual`.
- **Scaling.** `scaling_source` is either `observations` or a citation (`SAE J1979 PID 0C`).
  - With `observations`, leave `scale` and `offset` blank. The importer fits them from your readings and rejects
    the fit if any reading does not match.
  - With a citation, fill in `scale` and `offset`. The importer still checks them against the readings.
- **No guessing.** Leave a cell blank rather than estimate. Units come from the scan tool screen or a citation.
- **Avoid commas inside cells,** or quote the whole cell.

## Safety

- Any command that changes ECU state must have `is_state_changing` set to `true`. That covers clearing codes
  (`0x14`), actuator tests (`0x2F`), routines (`0x31`), writes (`0x2E`), resets (`0x11`) and security access
  (`0x27`).
- Those rows also need at least one `safety_warning_refs` entry, for example `engine_off_key_on`,
  `stored_hydraulic_pressure` or `lockout_tagout`.
- Recording them is fine. The app only sends them under ADR-015 section 5: manifest capability, app policy, a
  safety warning and the user's confirmation.
- Follow the manufacturer's procedure when you run a test with the scan tool. The capture does not change that.

## What the importer will compute

- Tier, from the content: units give tier 1, units plus ECU addressing give tier 2.
- Capabilities.
- File hashes.
- Scale and offset fitted from `observations.csv`.
- `import_report.json`, with the sessions, capture SHA-256 hashes, conflicts and any rejected rows.

## Not covered

- Broadcast signals are not read from this folder. Decode them in SavvyCAN's DBC editor, save the `.dbc`, and add it
  with `import-dbc`. That writes `signals.json` with confidence `observed` and makes the package format 2.
- Readings are matched to ISO 15765-2 responses (single and multi-frame). J1939 broadcast values have no request,
  so type `raw_hex` in `observations.csv` for them.
- Vehicle VINs are never imported: `vin_last8` stays in the staging folder.
