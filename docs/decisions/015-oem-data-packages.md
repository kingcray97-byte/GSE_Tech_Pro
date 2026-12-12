# ADR-015 — OEM support via versioned, declarative data packages (`.gseoem`)

- **Status:** Accepted
- **Date:** 2026-11-27
- **Owner:** architect

## Context

Heavy- and medium-duty OEM coverage (Allison, Cummins, CAT, Bendix/WABCO, WTEC, Volvo/Mack, …) is
data, not code: DTC descriptions, PID names/scaling, ECU addressing, and service/procedure templates
are large, change frequently, and vary per make, model, year and region. Compiling every OEM's data
into the app would make every OEM update a full recompile + reinstall. The plan
(`oem-data-packages.md`, approved 2026-11-27) splits a **compiled protocol engine** (J2534/RP1210,
ISO-TP, UDS client, J1939/J1587 — unchanged) from **versioned, declarative packages on disk**, so an
OEM update is a new `.gseoem` file, never a code change.

Ground truth (verified in code, 2026-11-27):

- The hook already exists: `IOemModule` / `IOemModuleRegistry` (`Core/Abstractions`), resolved by
  first `CanHandle` match when a `VehicleProfile` is saved (ADR-014). A `PackageOemModule : IOemModule`
  slots in with no UI change.
- `IDiagnosticAdapter` has **no raw-request path**: the host IPC (ADR-007,
  `HostProtocol.Version = 1`) only does list/connect/read-dtcs/clear-dtcs/live-data/freeze-frame/
  vehicle-info/ping. OEM live data and actuator/service requests need a new `open-channel` /
  `send-request` / `close-channel` path.
- Reference data (`Reference/Heavy duty OEM`, read-only, never bundled) gives DTC strings and PID
  names/scaling hints **but not** CAN addressing, UDS DIDs or request definitions. Unknown fields stay
  null / `TODO: needs spec from manual` (AGENTS.md rule 5), and the package **tier** reflects that.
- PDX/BIN files reuse numeric trouble codes heavily; display codes are unique. DTCs must be keyed by
  (package, display code), never by numeric code.

## Decision

### 1. Container and on-disk layout

A package is a **`.gseoem` zip** of JSON files plus a `manifest.json` carrying SHA-256 hashes for
every file. It is **declarative only** — it never contains executable code, scripts, DLLs, or model
weights. The loader refuses any entry that is not a known JSON/text/asset file.

Unpacked layout under `%ProgramData%\GseTechPro\oem\<id>\<version>\`:

```
manifest.json       package id, name, version, engineApi range, tier, match rules, priority,
                    capabilities, per-file SHA-256 + size, format version, optional source/coverage
ecus.json           OemEcu[]  — CAN ids, J1939 addresses, protocols (addressing is nullable)
dtcs.json           OemDtc[]  — display code (unique), description, numeric code, SPN/FMI, protocol
pids.json           OemPid[]  — name, unit, scaling (linear scale/offset, enum table, bitfield, string)
services.json       OemServiceTemplate[] — engine-known service id + parameter template, read-only vs
                    state-changing flag, required capability, safety-warning refs
procedures/         OemProcedure.json (one per file) — steps, safety-warning refs, citation
vehicles.json       OemVehicleEntry[] — make/model/year/region/engine → package, merged into the catalog
strings/            optional localized display strings (not used in the first slice)
```

A SQLite **FTS5 index** (keyed by package id + version) is **built at install time**, never shipped
inside the zip.

### 2. Versioning and `engineApi` range

- Package `version` is **SemVer** (`major.minor.patch`); the manifest also has a small integer
  `format_version` for the package *schema* (the two are independent).
- `engine_api_min` / `engine_api_max` (both SemVer, inclusive) bound the **compiled engine** the
  package was authored against. The loader rejects a package whose range does not contain the running
  engine's API version (reported over the host hello / `HostProtocol`). This is the mechanism that
  lets the engine move (risk 3) without a rewrite: a package declares the range it knows, and an
  engine outside it refuses to open the package rather than mis-parse it.
- `HostProtocol` gains an **additive `MinorVersion`** (see below); the engine API version it advertises
  is independent of the package `format_version`.

### 3. Install and rollback

- Install unpacks to the versioned directory and keeps the previous version in place, so a failed or
  bad install never leaves the tablet without a working package.
- The FTS5 index is rebuilt at install; a failed index build rolls back to the previous version.
- **Rollback** re-activates the previous version; **remove** deactivates (soft — the directory is kept,
  per rule 10, until the user/installer cleans up). Packages are activated/deactivated, never mutated
  in place.
- A `reload` event on the store lets the app re-resolve modules without restarting.

### 4. Quality tiers (shown in the UI)

| Tier | Content | Meaning |
|---|---|---|
| 0 | DTC descriptions only | read DTCs + descriptions |
| 1 | + PID names/units | list PIDs, show units |
| 2 | + addressing + live-data requests | real live data over the raw channel |
| 3 | + procedures / actuator tests | full service/procedure templates |

Allison from NEXIQ data is **tier 0–1**. The tier is in the manifest and drives a badge; the engine
never guesses beyond what the package declares.

### 5. Safety tiers (enforced by the engine, not trusted to the package)

- **Read-only default** (no gate): UDS `0x10`, `0x3E`, `0x19`, `0x22`; J1939 request + DM reads;
  J1587 reads.
- **State-changing** (`0x14`, `0x2E`, `0x2F`, `0x31`, `0x11`, `0x27`): the engine **refuses** unless
  **all four** hold: (a) the manifest declares a matching capability, (b) the app policy allows
  state-changing requests, (c) the service template carries a safety-warning reference, and (d) the
  user has explicitly confirmed. The policy is a pure, testable check (`UdsPolicy`) in Core shared by
  the host and the app; a package can only *request* a state-changing capability, never grant itself
  one. Read-only first is the mitigation for risk 4 (a wrong clear/actuation on a real ECU).

### 5a. OBD II modes stay off raw channels (decided 2026-11-28)

SAE J1979 / ISO 15031-5 OBD II modes (`$01`–`$0A`) are **never** sent through a raw channel, on any
protocol, read modes included. OBD II is served only by the built-in adapter path
(`IDiagnosticAdapter` → `Obd2Decoder` / the J2534 and RP1210 adapters). `UdsPolicy.IsObdMode` names
the range; the modes classify as `Unknown`, so no capability, app policy, safety warning or user
confirmation can unlock them. `RawRequestGuard` (host `send-request`, `HostDiagnosticAdapter`,
`J2534RawChannel`, simulator) refuses them with `policyRefused`, and the package loader rejects any
`services.json` entry that names one.

Why:
- **One implementation of a public standard.** J1979 is generic, not OEM data, so it belongs in the
  compiled engine, not in packages. A second route through packages would need its own scaling and
  tests and could disagree with the built-in readings.
- **Safety.** Mode `$04` (clear) must always pass the clear-DTCs confirmation (`ClearDTCsParams`,
  ADR-007 amendment 2026-11-28), and mode `$08` (control of on-board systems) has no reviewed
  use case. A raw route would get around both.
- **Byte overlap.** UDS services start at `0x10`, so `$01`–`$0A` cannot be confused with a whitelisted
  UDS service; refusing the range takes nothing away from OEM packages. Enhanced data sent on an
  OBD II channel (`0x22`, `0x19`) is UDS and follows §5 unchanged.

Consequences: an OEM package that needs an OBD II reading the engine does not support yet (for
example mode `$06` monitor results or mode `$07` pending codes) gets it by adding that mode to the
built-in OBD II path, not through the package.

Amended 2026-12-03: the built-in OBD II path now runs one mode `$08` test, TID `$01` (EVAP system
leak test), from the OBD II tool's Onboard Test page (`IDiagnosticAdapter.RunOnBoardTestAsync`).
It needs the technician's confirmation after a fuel-vapour safety notice (`OnBoardTestParams.Confirmed`,
checked by `OnBoardTestGuard` in the app-side adapter, the host and every adapter); every other TID is
refused. Raw channels still refuse mode `$08`.

### 5b. Real-device raw channels are read-only by construction (noted 2026-11-28)

The four-gate check in §5 runs only on the simulator. On real hardware no state-changing or unknown
service can reach the bus, whatever a package, the app policy or the user says, because none of the
gate inputs ever reach real-device code:

- **IPC carries no gate inputs.** `open-channel` takes only device, protocol and addressing, and
  `send-request` only the channel id, payload and timeout (ADR-007 amendment). The capability, app
  policy, safety warning and confirmation stay in the app's `PolicyGatedRawChannel` and are never
  sent to the 32-bit host.
- **Four default-deny checks, all with no enable switch**, all using `RawRequestGuard`
  (`UdsPolicy.Classify(payload[0]) == ReadOnly` or refuse with `policyRefused`):
  1. the app-side `HostDiagnosticAdapter`, before the request is written to the pipe;
  2. the host's `send-request` handler, against both the protocol asked for at open and the one the
     channel reported;
  3. `ReadOnlyRawChannel`, which `J2534DiagnosticAdapter` always wraps its raw channel in;
  4. `J2534RawChannel` itself, which treats every payload as UDS.
- **Protocols:** `J2534RawChannel` opens only UDS and OBD II channels; RP1210 raw channels are not
  implemented (`unsupported`). So J1939 raw requests, which the guard does not classify, cannot reach
  a real device either.
- **Simulator only:** `SimulatedRawChannel.SetAllowStateChanging` is an in-process, per-handle
  switch, off by default, with no IPC command. Responses are flagged `IsSimulated`. State-changing
  OEM services (clear `0x14`, routines `0x31`, actuator tests `0x2F`, …) therefore work end to end
  only against the simulator.

Consequence: enabling a state-changing OEM service on real hardware needs a new ADR. It has to decide
how the gate inputs (or a host-side re-check of them) cross IPC without letting the app, a package
or another pipe client grant itself the capability, and it has to keep §5a (OBD II modes never on
raw channels) and the clear-DTCs confirmation. Until then, real-device raw channels are reads only:
UDS `0x10`, `0x3E`, `0x19`, `0x22`.

**Amended by ADR-017** (`017-real-hardware-state-changing-services.md`, accepted 2026-12-11): `send-request`
stays read-only as described here, and a separate, host-checked `send-write` path carries writes. So far it
runs resets (`0x11`, `0x31`) and actuator tests (`0x2F`, `0x31`). It needs `addressing_confidence` (`source` or `observed`) on the ECU in
`ecus.json`; reset and actuator records also accept `engine_state` (`off`, `running`, `either`; missing = `off`)
and `emissions_related` (`true` = documentation only), and routine resets accept `max_duration_seconds`.

### 6. DTC identity

DTCs are keyed by **(package id, display code)**, never by numeric trouble code. Numeric codes are
shared across OEMs; display codes are unique within a package. The composite key is a documented
string helper (`OemPackageKeys.DtcKey`) so the data layer, FTS index, and `PackageOemModule` all use
one rule.

### 7. Unknowns are null / `TODO`, never invented

Any spec the reference data does not provide — scaling, addressing, units, torque/pressure values,
procedures — is `null` in JSON and `TODO: needs spec from manual` where the UI needs a placeholder.
Nothing is synthesized (AGENTS.md rule 5). A `source`/`coverage_note` field records where the data
came from and what is still missing.

### 8. Folder ownership (recorded in AGENTS.md)

| Path | Owner |
|---|---|
| `src/GseTechPro.Oem/`, `tests/GseTechPro.Oem.Tests/` (loader, validator, store) | `database` |
| `tools/oem-packager/` (developer-side PDX/BIN/OTX → `.gseoem` importer) | `rag-ingest` |
| `data/oem-packages/` (package source content) | `gse-domain-expert` |

The PDX/BIN/OTX importer is **developer-side only and never ships** on the tablet; `odxtools` is never
a runtime dependency (plan decision 2).

### 9. Host IPC additions (additive, ADR-007 amended)

Three new commands — `open-channel`, `send-request`, `close-channel` — plus typed param/result DTOs in
`HostIpcContracts.cs`, and a new `HostProtocol.MinorVersion = 1` constant. The existing major
`HostProtocol.Version = 1` and its hello check are **unchanged**; the hello frames also advertise the
minor version (default `0` for a peer that predates it). Payload bytes cross the JSON control channel
as base64. An older host replies `unknown_command` to the new commands, so the client can probe and
degrade (the raw path is only needed when an OEM package declares tier-2+ addressing).

### 10. Core contracts (this phase, Phase 1)

- `OemPackageManifest`, `OemMatchRules`, `OemFileEntry`, `OemEcu`, `OemDtc`, `OemPid`,
  `OemServiceTemplate`, `OemProcedure`, `OemVehicleEntry`, plus `OemPackageJson` (snake_case helpers
  mirroring `ScopeJson`), `SemanticVersion` + `EngineApiRange`.
- `IOemPackageStore` (install/list/get/remove/rollback/reload event), `IOemPackageLoader`
  (validate + open), `IRawDiagnosticChannel` (open-channel/send-request/close), `IUdsServicePolicy`
  (`UdsPolicy` pure engine + `UdsPolicyRequest`/`UdsPolicyDecision`), and the raw-channel response /
  negative-response (NRC) model.

### 11. Format 2: automotive sections (added 2026-12-06)

Light-duty (automotive) OEM data brings content that heavy-duty packages did not have. Format 2 adds
five **optional** list-shaped files next to `ecus.json`. A package that carries any of them must
declare `format_version: 2`; a package without them stays `format_version: 1` and is byte-identical
to before. The loader accepts format 1 and 2. An older app refuses a format-2 package with a clear
message instead of misreading it.

| File | Contract | Holds | Bus use |
|---|---|---|---|
| `topology.json` | `OemNetwork[]` | networks/buses (kind, OEM transport name, bit rate, 11/29-bit, functional id, gateway ECU, platforms) and each ECU's request/response id and OEM module address on that bus | read-only |
| `coding.json` | `OemCodingDefinition[]` | ECU coding / adaptation blocks: DID or channel, length, session, security access, bit fields with named values | `0x2E`, capability `ecu_coding` |
| `actuators.json` | `OemActuatorTest[]` | bi-directional controls: `io_control` (`0x2F`, DID + control options) or `routine` (`0x31`), parameters, max duration, preconditions | capability `actuator_test` |
| `resets.json` | `OemResetService[]` | resets/relearns: purpose (service interval, adaptation reset, relearn, …) and method (`0x11` reset type, `0x31` routine, `0x2E` DID write, or a procedure) | capability `reset_services` |
| `signals.json` | `OemCanMessage[]` | broadcast CAN messages (added 2026-12-09): CAN id, 11/29-bit, length, cycle time, transmitting ECU, network, and signals with DBC semantics (start bit, length, `little_endian`/`big_endian`, signed, scale, offset, min/max, unit, named values, multiplexing) | read-only: decoded from frames on the bus, never sent |

PID request fields (added 2026-12-09): a `pids.json` record may also say where the value lives:
`ecu_id`, `service` (`0x01`, `0x22`, `0x21`, …), `identifier` (PID / DID / local id), `byte_offset` (first value
byte after the echoed identifier), `bit_offset`, `bit_length`, `is_signed` and `byte_order` (default big endian).
All are optional and null when the source does not give them; older records stay valid. Physical value =
raw × `scale` + `offset` as before.

Rules (enforced by `OemPackageLoader` and mirrored by `tools/oem-packager`):

- Every record carries `confidence`: `source` (read from an OEM data source), `derived` (computed by
  a rule in the extraction, for example request id = `0x700` + module address), `observed` (bus
  capture) or `unverified` (default). Unknown values stay null (§7).
- Every coding, actuator and reset record names a `required_capability` the manifest declares and
  at least one `safety_warning_refs` entry, as state-changing service templates do (§5). The four
  gate conditions of §5 still apply at run time; these files only describe data.
- An entry whose bus identifier is still unknown (no DID, routine id, reset type, …) is accepted as
  **documentation only** and reported as a warning. The engine must not offer it for execution.
- ECU references must exist in `ecus.json`; procedure references in `procedures/`; a message's
  `network_id` in `topology.json`.
- A `signals.json` message id must fit its width (11-bit ≤ `0x7FF`); a little-endian signal must lie inside
  the payload. Community-decoded data (bus captures, DBC files from public repositories) carries
  `observed` or `unverified`, never `source`.
- OEM transport names (`GMLAN_11`, `FORD_UDS_CAN`, …) never go in a `ProtocolType` field. The packager
  maps them to `uds`/`manufacturer` and keeps the raw name as a `topology.json` network `transport`.
  An automotive `global` region becomes `domestic`, `asian` and `european`, never `heavy_duty`.

Several packages per vehicle (added 2026-12-06): `PackageOemModuleSet` still picks one lead package
(priority, version, id) for ECUs, PIDs, services and procedures, and also loads every other package that
matches the vehicle as a companion (`OemPackageSession.Companions`). `FindDtc` takes the first package in
that order with a description; when another matching package words the code differently, the DTC row
cites the package used and names the others. This lets one make span packages (GM GDS 2 is split by
code range because one `dtcs.json` would exceed the packager's per-file limit) without the packager choosing
between module-dependent texts. A companion that fails to open is skipped.

Matching cars by region (added 2026-12-11): the selector groups car brands as domestic, asian or european, but a VIN
only tells where the car was assembled, so a US-built Toyota reads as domestic. For a package that names its makes,
the three car regions therefore match each other. `heavy_duty` matches only itself, and VINs of heavy-truck
makers get the `heavy_duty` region, so a Volvo truck uses `volvo-mack` and never Volvo car data. A package
make that has no vehicles listed is offered in the selector under "Year not specified" as "Model not listed".

Not decided here: how the app presents and runs these sections (topology view, coding editor,
actuator and reset screens). Those are later features; until then the data is loaded and validated
but not executed.

## Alternatives considered

- **Compile OEM data into the app**: rejected — every OEM update is a recompile + reinstall and the
  data is large; the whole point is versioned data packages.
- **Store OEM data in the main SQLite DB (not packages)**: rejected — mixes versioned, replaceable
  content with per-tablet user data, complicates rollback, and couples the DB migration path to OEM
  releases.
- **Ship code in packages (plugin DLLs / Lua)**: rejected — violates the "no code in packages" rule,
  defeats the safety gate (the engine must be the only place that issues bus writes), and is a
  supply-chain/signing risk.
- **A separate process for the loader**: rejected — the loader is plain C# (zip + JSON + hash); it
  belongs in `src/GseTechPro.Oem/` and runs in the app, off the UI thread (tablet limits, rule 7).
- **Key DTCs by numeric trouble code**: rejected — numeric codes are reused across OEMs (plan
  ground-truth); display codes are unique per package.

## Consequences

- `device-comms` (Phase 2) implements the raw-request path against `IRawDiagnosticChannel` +
  `HostCommands.OpenChannel/SendRequest/CloseChannel`, the ISO-TP segmenter/reassembler, the UDS client
  over the `UdsServices` whitelist, the safety gate via `UdsPolicy`, and a simulator ECU fixture.
- `database` (Phase 3) implements `IOemPackageLoader`/`IOemPackageStore` in `src/GseTechPro.Oem/`,
  the FTS5 index, and `PackageOemModule : IOemModule` (registered before `GenericOemModule`).
- `rag-ingest` builds the developer-side `tools/oem-packager/`; `gse-domain-expert` authors
  `data/oem-packages/allison/`.
- `architect` owns this ADR, the Core contracts, and the amended ADR-007 note.
- Referenced from `docs/ARCHITECTURE.md` §1.1.1 (host IPC) when the raw path is wired in Phase 2.
