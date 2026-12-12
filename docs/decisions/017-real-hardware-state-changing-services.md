# ADR-017 — State-changing OEM services on real hardware

- **Status:** Accepted by the project owner, 2026-12-11 (proposed 2026-12-09). Built so far: ECU resets (`0x11`), routine resets (`0x31`) and actuator tests (`0x2F`, `0x31`), see "As built"
- **Date:** 2026-12-09
- **Owner:** architect
- **Amends:** ADR-015 §5 and §5b, ADR-007 (host IPC, new minor version)

## Context

ADR-015 §5b makes real-device raw channels read-only by construction. The four-gate check in §5
(package capability, app policy, safety warning, technician confirmation) runs only against the
simulator, because none of those inputs ever cross the IPC to the 32-bit host, and four separate
default-deny checks refuse every non-read service. §5b ends: *"enabling a state-changing OEM service
on real hardware needs a new ADR."* This is that ADR.

Why now: OEM packages can now describe writes. Format 2 adds `coding.json`, `actuators.json` and
`resets.json`, and the vendor-tool extractions hold this data in volume. For example, Cummins INSITE 8.8
has 992 coding, 235 actuator and 135 reset DIDs, 2,487 `0x2E` writes and a ready-made engine safety gate,
and Allison DOC has 45 resets and 17 actuator tests. The data loads and validates, but no screen can use it.

Ground truth (verified in code, 2026-12-09):

- `UdsPolicy.Check` (`Core/Contracts/RawDiagnosticContracts.cs`) is the pure four-gate check.
  `PolicyGatedRawChannel` applies it app-side. `UdsPolicyRequest.AppPolicyAllowsStateChanging` is
  never set to `true` anywhere in `src/`: there is no switch today.
- IPC `open-channel` takes device, protocol and addressing; `send-request` takes only channel id,
  payload and timeout (`HostIpcContracts.cs`, `HostProtocol.Version = 1`, `MinorVersion = 1`).
- `RawRequestGuard` refuses every non-read payload in `HostDiagnosticAdapter`, the host
  `send-request` handler, `ReadOnlyRawChannel` and `J2534RawChannel`.
- `clear-dtcs` already crosses the IPC with a confirmation: `ClearDTCsParams.Confirmed`, checked by
  `DtcClearGuard` on both sides. Mode `$08` TID `$01` does the same through `OnBoardTestGuard`. These are
  the existing patterns for one confirmed, fixed operation.
- The pipe is `CurrentUserOnly` with a per-launch 32-byte token passed on the host's command line
  (ADR-007). Any process of the same Windows user that reads that command line can act as the app.
- Settings that unlock something risky already sit behind an administrator: the cloud AI route needs
  the installer's config **and** an administrator PIN in Setup (ADR-013).
- `OemActuatorTest` and `OemResetService` carry `Preconditions`, `Session`, `RequiresSecurityAccess`,
  `Confidence` and (actuators) `MaxDurationSeconds`. `OemCodingDefinition` has `Session`,
  `RequiresSecurityAccess` and `Confidence`, but no `Preconditions`.
- RP1210 raw channels are not implemented, and J1939 requests are not classified by `UdsPolicy`.

### Risks this decision must control

| # | Risk | Example |
|---|---|---|
| R1 | Software bug sends a write nobody approved | Wrong payload, a reused confirmation, a retry loop |
| R2 | Package grants itself a write | A crafted or corrupt `.gseoem` declaring capabilities and warnings |
| R3 | Write in an unsafe vehicle state | Engine running, vehicle moving, GSE coupled to an aircraft, hydraulics pressurised |
| R4 | Write to the wrong ECU or vehicle | Stale channel, wrong addressing, wrong package for the engine |
| R5 | Actuator left on | App crash or pipe drop mid-test leaves a solenoid energised or a routine running |
| R6 | Coding left wrong | Power loss or NRC mid-write; original value unknown |
| R7 | Emissions tampering | Writes that defeat emissions controls (Clean Air Act and equivalents) |
| R8 | Another same-user process drives writes | Reads the token from the host's command line |

R8 is only partly controlled. A process running as the same Windows user can already script the
app's UI, so user mode can't fully defend against it. This ADR aims to stop R1–R7 and to make sure
R8 still needs an administrator's setting and leaves an audit record.

## Decision

### 1. `send-request` stays read-only for ever; writes get their own path

The read path and its four guards are unchanged. A new IPC command, **`send-write`**
(`HostProtocol.MinorVersion = 2`), is the only way a state-changing byte can reach a real bus. It is
handled by a separate host component, `WriteSession`, which is the only real-device code allowed to
call the transport with a non-read payload. `J2534RawChannel` and `ReadOnlyRawChannel` keep refusing
writes, so a bug on the read path still can't write (R1).

### 2. The host decides, from inputs the app cannot forge

The host doesn't trust any gate value the caller sends. For each `send-write`, `WriteSession` checks:

1. **Administrator policy (replaces `AppPolicyAllowsStateChanging`).** The host reads it from
   `%ProgramData%\GseTechPro\policy\device-writes.json`. The installer gives that file an ACL that only
   lets administrators write it. It is off by default, and enables writes per capability (`clear_dtc`,
   `reset_services`, `actuator_test`, `ecu_coding`) and per package id. Setup changes it through an
   elevated helper with a UAC prompt; the normal, non-elevated app process can't change it. (R2, R8)
2. **The package, re-read by the host.** The request names `{package_id, version, sha256,
   section, record_id}`. The host opens that installed package from the store, checks its hash and
   reads the record itself. The record must declare a capability that is in the manifest and that the
   policy enables, and must carry at least one resolvable `safety_warning_refs` entry. Its
   `confidence` must be `source` or `observed`; `derived` and `unverified` are never executed. It must
   have a bus identifier (documentation-only entries are refused, as ADR-015 already says). (R2)
3. **The payload matches the record.** The host builds the expected bytes from the record: service id,
   DID, routine id or reset type, control option, and value inside the record's declared range or
   named values. The request's payload must equal them. A payload the record doesn't describe is
   refused. (R1, R2)
4. **The channel matches the record.** The open channel's addressing must equal the record's ECU
   addressing, and that addressing must itself be `source` or `observed`. (R4)
5. **A single-use approval.** The app sends an approval of `{nonce, expires_utc (≤ 30 s), technician_id,
   payload sha256, record ref, preconditions acknowledged}`. The host keeps the nonces it has used for the
   session and refuses a repeat, an expired approval, or one whose hash doesn't match the payload. The host
   can't prove a person pressed the button, but a bug can't reuse one approval for a different or repeated
   write. (R1)
6. **Not emissions-related.** Records marked `emissions_related: true` are never executed (§6). (R7)

Any failure returns `policyRefused` with the name of the failed check, and sends nothing.

### 3. Vehicle-state preconditions are checked on the bus, and asked when they can't be

Before each write, the host reads the state the record needs (`engine_state`: `off`, `running`,
`either`; default `off`):

- Engine speed (J1939 SPN 190, or the OEM PID the package names), vehicle speed (SPN 84 / 1624),
  and parking brake (SPN 70) where they are broadcast.
- Battery voltage, only if the record states a range. This ADR sets no voltage figure (AGENTS.md
  rule 5). Without a stated range, the technician confirms that a charger is connected.

A signal that can't be read becomes a checklist item the technician must tick. It is never skipped.
Every write also shows the standing GSE checklist (AGENTS.md rule 6): lockout/tagout where the
procedure requires it, stored hydraulic pressure released, high-voltage isolation, and the equipment
not coupled to or close to an aircraft. (R3)

### 4. Each kind of write gets the safeguards it needs

| Kind | Services | Extra safeguards |
|---|---|---|
| Clear codes | `0x14` | Same confirmation as the built-in clear-DTCs (`DtcClearGuard`); no read-back needed |
| ECU reset / relearn | `0x11`, `0x31` | Preconditions; host waits for the ECU to come back and reports it |
| Actuator test | `0x2F`, `0x31` | `max_duration_seconds` required (refused without it). The **host** runs a watchdog that sends return-control (`0x2F … 00`) or routine stop (`0x31 02`) at the time limit, on cancel, and when the pipe drops or the app dies. The host keeps `0x3E` TesterPresent going during the test. (R5) |
| Coding | `0x2E` | The host reads the DID first (`0x22`), stores the original value in the audit record, writes, reads back and compares. If they differ, or after an NRC, it offers to restore the original. A write is refused if the original can't be read. (R6) |

The host handles NRC `0x78` (response pending) up to the record's limit. `0x22` (conditions not
correct) and `0x33` (security access denied) are shown to the technician as they are, never retried
automatically.

### 5. Security access (`0x27`) stays out

The engine never computes seed/key responses, and a package may not carry keys or key algorithms.
A record with `requires_security_access: true` runs only through an OEM-licensed path that supplies the
key, and this ADR adds none. Until there is one, those records are documentation only. Flashing and
programming (`0x34`–`0x37`) stay outside the whitelist (`Unknown`), and §5a (OBD II modes never on raw
channels) is unchanged.

### 6. Emissions-related records are never executed

Packages gain `emissions_related` (bool, default `null`) on coding, actuator and reset records. The
packager sets it from the source (for example INSITE aftertreatment and DEF/SCR DIDs). `true` means documentation only. `null` on a `0x2E` coding record
in an engine or aftertreatment ECU is treated as `true` until a person reviews it. (R7)

### 7. Audit record, kept by the host

The host appends one line per `send-write` (allowed or refused) to
`%ProgramData%\GseTechPro\audit\device-writes.jsonl`: time, technician id, VIN where read, ECU address,
package/version/sha256, record id, payload, preconditions read and ticked, before/after values,
result or NRC. The app can't skip this record because the host writes it. It stays on the tablet
(offline first, no telemetry) and is never deleted by the app (AGENTS.md rule 10). The app also adds a
repair-history entry for the job.

### 8. App screens

The coding, actuator and reset screens (ADR-015 "not decided here") follow these rules:

- An entry is offered only when the host would accept it (`confidence`, identifier, capability,
  policy, not emissions-related). Other entries are shown as documentation with the reason.
- Before anything is sent, the screen shows the safety warning text in full, the preconditions checklist
  and the bytes to be sent. The technician holds a confirm button for 2 s (glove-friendly, at least
  44×44 px, AGENTS.md rule 8). One confirmation sends one write.
- A Stop control stays visible for the whole actuator test, and the time limit counts down on screen.
- Every write runs against the simulator first (AGENTS.md rule 4). The simulator ECU fixture models
  read-back, NRCs `0x22`/`0x33`/`0x78`, return-control and a dropped connection.

### 9. Scope and rollout

| Phase | Enables | Transport |
|---|---|---|
| A | `0x14` clear and `0x11` reset from packages | J2534 ISO 15765 (11- and 29-bit) |
| B | `0x2F` and `0x31` actuator tests and routines with the host watchdog | J2534 ISO 15765 |
| C | `0x2E` coding with read-back and restore | J2534 ISO 15765 |
| Later | J1939 / RP1210 writes (DM3/DM11 clears, DM14 memory access, OEM proprietary PGNs) | Needs an RP1210 raw channel and a J1939 classifier equivalent to `UdsPolicy`; a separate amendment |

Each phase ships only after its simulator tests and one supervised run on a bench ECU pass.

## Contract changes (proposed; Core is owned by `architect`)

- `HostProtocol.MinorVersion = 2`; `HostCommands.SendWrite = "send-write"`; `SendWriteParams
  {ChannelId, RecordRef {PackageId, Version, Sha256, Section, RecordId}, Payload, Approval {Nonce,
  ExpiresUtc, TechnicianId, PayloadSha256, PreconditionsAcknowledged[]}}`; `SendWriteResult {Response,
  Before?, After?, Verified?, AuditId}`; error codes `policyRefused` (with failed check),
  `preconditionFailed`, `approvalExpired`, `approvalReused`, `verifyMismatch`.
- `OemCodingDefinition` gains `Preconditions`, `EngineState` and `EmissionsRelated`;
  `OemActuatorTest` and `OemResetService` gain `EngineState` and `EmissionsRelated`. Loader rule: an
  actuator test without `max_duration_seconds` is documentation only.
- `UdsPolicyRequest.AppPolicyAllowsStateChanging` is filled from the host-read administrator policy
  on real hardware; the simulator keeps its per-handle switch.

## Alternatives considered

- **Send the four gate values over IPC** (add `capability`, `appPolicy`, `hasWarning`, `confirmed` to
  `send-request`). Any pipe client sets them all to true, so a bug or R8 grants itself writes.
  Rejected; this is what §5b warned about.
- **Move the gate entirely into the app and let the host trust it.** It's simpler, but the host
  is the last code before the bus and the only place that sees a pipe drop. The watchdog (R5) and the
  audit record would depend on the app staying alive. Rejected.
- **Host shows its own confirmation dialog.** The host is a headless 32-bit process with no UI
  thread, and a second window would break the touch layout. Rejected; the host checks a single-use
  approval instead, bound to the exact payload.
- **App PIN instead of an administrator-only policy file.** The PIN lives in data the app process
  can write, so a bug or R8 can flip it. Rejected for writes, though it stays fine for the AI route,
  where the worst case is a cloud call.
- **Allow `0x27` with keys shipped in packages.** That would distribute OEM security secrets and
  invite emissions tampering (R7). Rejected.
- **Keep real hardware read-only for ever.** It's the safest option, but technicians would still
  need INSITE, Allison DOC and the other vendor tools for every reset and actuator test, which is the
  gap this app exists to close. Rejected in favour of the phased, gated rollout.

## Consequences

- Package data alone can never unlock a write on a truck. It takes an administrator policy, a
  `source`/`observed` record and addressing, a matching payload, a fresh approval, and the vehicle's
  state.
- Most extracted write data stays documentation only, because it lacks observed addressing, needs
  security access, is emissions-related or has no time limit. For Cummins that means tier 2
  addressing from a bus capture comes first.
- `device-comms` builds `WriteSession`, the watchdog and the audit record in Host32. `database` adds the
  contract fields to the loader and packager. `installer-deploy` adds the policy and audit folder ACLs
  and the elevated policy helper. `ui-winui` builds the three screens. `tester` adds the simulator
  fixtures.
- ADR-015 §5b stays true for `send-request`. Its closing sentence now points here.

## As built: resets (2026-12-11)

The first slice of phase A covers **ECU reset (`0x11`) from `resets.json`** only. Package `0x14` clears wait;
the built-in clear-codes function already covers that need. DID-write resets (`0x2E`) are
refused and wait for phase C; routine resets came with phase B below. The slice has passed tests against fake adapters only. The
supervised bench-ECU run required by §9 has **not** been done.

Choices made where this ADR was open, or where the code is stricter:

- **Policy entries name exact package contents.** An entry holds package id, version and the SHA-256 of
  `manifest.json` (which lists every file's hash), because the package store itself is writable by normal
  users. An updated or altered package needs a new approval. This answers open question 2: the shop
  administrator approves each package on each tablet.
- **The host checks who can change the policy file.** If anyone but administrators or the system can, the file
  is ignored.
- **`prepare-write`** is a second new command. It runs every check that needs no approval and returns the bytes,
  the full safety text and the checklist, so the app shows the host's view. `send-write` repeats every check.
- **`OemEcu.addressing_confidence`** is a new package field. Missing means refused.
- **Missing audit record means no write.** A "sending" line is flushed to disk before the request goes out, and
  a "result" line follows.
- **Always refused:** reset type `0x00` or above `0x7F`, the programming session (`0x02`), and broadcast CAN ids.
- **Parking brake** is always a checklist item for now: the adapters do not decode SPN 70.
- **Technician id** is the technician selected in the app (open question 1, until sign-in exists).
- Error codes use the existing snake_case style (`policy_refused`, `precondition_failed`, `approval_expired`,
  `approval_reused`).

## As built: routine resets and actuator tests (2026-12-11)

The project owner asked for phase B before the phase A bench run. The code is built and tested against fake
adapters; **the bench-ECU run of §9 is still owed for both phases**.

- **Watchdog (`WriteRun`, in the host).** A started test is ended with return-control (`0x2F … 00`) or stop routine
  (`0x31 02`) at the package's `max_duration_seconds` (counted from before the start request), on Stop, after three
  unanswered TesterPresent requests, and when the app disconnects, closes or dies. The stop goes out before the
  adapter is released and is tried three times. It needs no approval. If the start gets no valid answer, the host
  sends the stop at once, because the test may be running.
- **New commands:** `write-status` (time left, or how the run ended) and `stop-write`. One run at a time.
- **Time limit required.** An actuator test without `max_duration_seconds` is documentation only. Routine resets
  accept the same optional field: with it they are followed and stopped like a test; without it the host only starts
  them, and refuses those that need a non-default session, because the ECU would drop that session within seconds.
- **Emissions:** a reset with purpose `regeneration` is refused unless a person has set `emissions_related` to `false`.
- **Parameters** come from the package defaults. A test that needs a value the package does not give is refused.
- **Separate administrator switch** for `actuator_test`. Allowing resets does not allow tests. `reset_services`
  now covers `0x31` resets as well as `0x11`.
- **Leaving the Onboard Test page stops the test**, because Stop is only on that page.
- **Not covered:** if the host process is killed or the tablet loses power or goes to sleep, no stop request is sent.
  The ECU then falls back by itself only if it ends the control when its session times out. The bench run must check
  this for each module.

## Open questions

1. How technicians are identified (`technician_id`) before per-technician sign-in exists: the shop's
   technician list, or the Windows user?
2. Who approves each package for writes in the policy file: the shop administrator alone, or a
   reviewed list shipped with releases? *Answered for resets: the shop administrator, see "As built".*
3. Whether Phase A also covers J1939 DM3/DM11 clears through the built-in path, since they're public
   standard messages, before the RP1210 raw channel exists.
