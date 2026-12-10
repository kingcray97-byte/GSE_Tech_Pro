"""Add Cummins INSITE coding, actuator and reset records to the cummins package as documentation only.

Additive step on top of the INSITE merge (``insite.py``). It reads the INSITE extraction's DID dictionary
and writes ``coding.json``, ``actuators.json`` and ``resets.json`` (format 2). Nothing here can be sent to
a vehicle:

* coding entries carry their DID but no fields, actuator and reset entries carry no identifier, so the
  loader marks every one documentation only (ADR-015 section 11);
* real-hardware writes stay refused until ADR-017 is accepted and built, and even then need observed
  addressing, which INSITE does not publish;
* each entry names the capability it would need, the shared safety warnings and INSITE's own
  preconditions, so the data is ready for the ADR-017 screens.

INSITE starts its tests and resets by writing a DID with WriteDataByIdentifier (0x2E). The package
actuator format only describes InputOutputControl (0x2F) and RoutineControl (0x31), so the DID is given
in the description, not as an identifier.

Run from ``tools/oem-packager``::

    python -m oem_packager.insite_writes --insite <dir> --package ../../data/oem-packages/cummins --out out/cummins-writes
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from . import model
from .package import build_package, json_bytes, validate_path
from .source import compute_tier

GENERIC_ECU_ID = "insite_ecm"
SAFETY_REFS = ["sw-engine-state-change", "sw-lockout-tagout", "sw-wheel-chocks"]
ACTUATOR_REFS = SAFETY_REFS + ["sw-moving-machinery", "sw-hot-surface", "sw-aircraft-proximity"]
EMISSIONS_RE = re.compile(r"\b(aft|aftertreatment|def|scr|dpf|doc|egr|nox|urea|doser|soot|ash|regen\w*)\b|^aft_", re.I)
DOC_ONLY = ("Documentation only: real-hardware writes are refused until ADR-017 is accepted and built, "
            "and INSITE publishes no CAN addressing for this ECU.")


def _clean(text: Any) -> str | None:
    if not isinstance(text, str):
        return None
    text = re.sub(r"\s+", " ", text).strip()
    return text or None


def _words(name: str) -> str:
    return name.replace("_", " ")


def _emissions(name: str) -> bool:
    return bool(EMISSIONS_RE.search(_words(name)) or EMISSIONS_RE.search(name))


def _value_text(d: dict) -> str:
    parts = []
    if d.get("datatype"):
        parts.append(f"{d['datatype']} value")
    if d.get("data_length"):
        sign = {"S": "signed", "U": "unsigned"}.get(d.get("sign") or "", "")
        parts.append(f"{d['data_length']} byte(s){' ' + sign if sign else ''}")
    if d.get("resolution") is not None:
        parts.append(f"resolution {d['resolution']:g}")
    if d.get("engr_min") is not None and d.get("engr_max") is not None:
        parts.append(f"range {d['engr_min']:g} to {d['engr_max']:g}")
    unit = _clean(d.get("unit") or d.get("unit_raw"))
    if unit:
        parts.append(f"unit {unit}")
    text = ", ".join(parts)
    choices = [f"{v.get('value')} = {v.get('label')}" for v in d.get("enum_values") or [] if v.get("label") is not None]
    if choices:
        text += ("; " if text else "") + "values: " + ", ".join(choices[:24]) + (" ..." if len(choices) > 24 else "")
    return text


def _common(d: dict, writes: set[int]) -> list[str]:
    did = d["did"]
    notes = []
    if did in writes:
        notes.append(f"INSITE writes DID 0x{did:04X} with WriteDataByIdentifier (0x2E).")
    else:
        notes.append(f"DID 0x{did:04X}; INSITE lists no write service for it.")
    value = _value_text(d)
    if value:
        notes.append(value[0].upper() + value[1:] + ".")
    if d.get("security_domain"):
        notes.append(f"Needs service-tool security access ({d['security_domain']}).")
    if d.get("mandatory_save_restore"):
        notes.append("INSITE saves this value before and restores it after a calibration change.")
    if _emissions(d.get("name") or ""):
        notes.append("Emissions-related (aftertreatment/EGR): never executed (ADR-017 section 6).")
    notes.append(DOC_ONLY)
    return notes


def _ecu_for(d: dict, ecu_by_module: dict[int, str]) -> str:
    mods = [m for m in d.get("modules") or [] if m in ecu_by_module]
    return ecu_by_module[mods[0]] if len(mods) == 1 else GENERIC_ECU_ID


def _source(d: dict) -> str:
    return (f"Cummins INSITE 8.8 PCL CBF DID {d['did']} ({_clean(d.get('ffs_name')) or d.get('name')}); "
            f"INSITE kind '{d.get('kind')}'")


def _purpose(name: str) -> str:
    n = _words(name).lower()
    for pat, purpose in ((r"regen", "regeneration"), (r"relearn|learn", "relearn"), (r"adapt", "adaptation_reset"),
                         (r"calibrat", "calibration"), (r"maint|service|interval|oil|filter", "service_interval")):
        if re.search(pat, n):
            return purpose
    return "other"


def build_write_records(dataset: dict, ecu_by_module: dict[int, str]) -> tuple[list, list, list, dict]:
    writes = {s["did"] for s in dataset.get("services", [])
              if s.get("state_changing") and s.get("sid") == "0x2E" and isinstance(s.get("did"), int)}
    gate = dataset.get("safety_gate") or {}
    preconditions = [p for p in gate.get("preconditions") or [] if _clean(p)]
    coding, actuators, resets = [], [], []
    emissions = 0
    for d in dataset.get("dids", []):
        kind, did, name = d.get("kind"), d.get("did"), _clean(d.get("name"))
        if kind not in ("coding", "actuator", "reset") or not isinstance(did, int) or not 0 <= did <= 0xFFFF or not name:
            continue
        emissions += _emissions(name)
        rid = f"insite_did_{did:04x}"
        desc = " ".join([f"{_words(name)}."] + _common(d, writes))
        common = {"id": rid, "ecu_id": _ecu_for(d, ecu_by_module), "name": _words(name), "description": desc,
                  "session": None, "requires_security_access": bool(d.get("security_domain")),
                  "confidence": "source", "source": _source(d)}
        if kind == "coding":
            length = d.get("data_length")
            coding.append({**common, "kind": "did_write", "did": did, "adaptation_channel": None,
                           "length_bytes": length if isinstance(length, int) and 1 <= length <= 4096 else None,
                           "fields": [], "platforms": [], "required_capability": "ecu_coding",
                           "safety_warning_refs": SAFETY_REFS})
        elif kind == "actuator":
            actuators.append({**common, "method": "io_control", "did": None, "routine_id": None,
                              "control_options": [], "parameters": [], "max_duration_seconds": None,
                              "preconditions": preconditions, "required_capability": "actuator_test",
                              "safety_warning_refs": ACTUATOR_REFS})
        else:
            resets.append({**common, "purpose": _purpose(name), "method": "did_write", "reset_type": None,
                           "routine_id": None, "did": None, "data_hex": None, "procedure_id": None,
                           "preconditions": preconditions, "platforms": [], "required_capability": "reset_services",
                           "safety_warning_refs": SAFETY_REFS})
    for s in dataset.get("services", []):
        if s.get("sid") == "0x11" and s.get("state_changing"):
            resets.append({"id": "insite_ecu_reset_" + (s.get("subfunction") or "x").lower().replace("0x", ""),
                           "ecu_id": GENERIC_ECU_ID, "name": f"ECU {_clean(s.get('name')) or 'reset'}".strip(),
                           "description": f"ECUReset (0x11) subfunction {s.get('subfunction')}, as INSITE sends it. "
                                          + DOC_ONLY,
                           "purpose": "ecu_reset", "method": "ecu_reset", "reset_type": None, "routine_id": None,
                           "did": None, "data_hex": None, "procedure_id": None, "preconditions": preconditions,
                           "session": None, "requires_security_access": False, "platforms": [],
                           "required_capability": "reset_services", "safety_warning_refs": SAFETY_REFS,
                           "confidence": "source", "source": f"Cummins INSITE 8.8 service {s.get('id')}"})
    stats = {"coding": len(coding), "actuators": len(actuators), "resets": len(resets),
             "emissions_related": emissions, "write_dids": len(writes),
             "security_access": sum(1 for r in coding + actuators + resets if r["requires_security_access"])}
    return coding, actuators, resets, stats


def merge_writes(insite: Path, package: Path, out: Path) -> dict:
    dataset = json.loads((insite / "dataset.json").read_text(encoding="utf-8"))
    if out.exists():
        shutil.rmtree(out)
    shutil.copytree(package, out)
    for p in out.glob("*.gseoem"):
        p.unlink()
    read = lambda name, default: (json.loads((out / name).read_text(encoding="utf-8"))
                                  if (out / name).exists() else default)
    manifest, ecus, pids = read("manifest.json", {}), read("ecus.json", []), read("pids.json", [])
    ecu_by_module = {}
    for e in ecus:
        m = re.fullmatch(r"insite_module_(\d+)", str(e.get("id")))
        if m:
            ecu_by_module[int(m[1])] = e["id"]
    if not ecu_by_module:
        raise SystemExit("cummins tree has no insite_module_* ECUs; run oem_packager.insite first")
    if GENERIC_ECU_ID not in {e.get("id") for e in ecus}:
        ecus.append({"id": GENERIC_ECU_ID, "name": "Cummins engine ECM (INSITE)",
                     "description": "Engine control module as INSITE addresses it, for records that apply to "
                                    "every INSITE module variant. INSITE publishes no CAN addressing. "
                                    + model.TODO_SPEC + " (CAN ids, J1939 address).",
                     "request_id": None, "response_id": None, "target_address": None, "source_address": None,
                     "protocols": ["j1939"], "source": "Cummins INSITE 8.8 extraction; addressing not published"})

    coding, actuators, resets, stats = build_write_records(dataset, ecu_by_module)
    # AGENTS.md rule 6: the existing NEXIQ procedures (engine tests such as DPF restriction) carry no
    # safety warnings. Add the shared engine warnings; never remove or replace existing ones.
    warned = 0
    for proc_path in sorted((out / model.PROCEDURE_DIR.rstrip("/")).glob("*.json")):
        proc = json.loads(proc_path.read_text(encoding="utf-8"))
        if not proc.get("safety_warning_refs"):
            proc["safety_warning_refs"] = list(SAFETY_REFS)
            proc_path.write_bytes(json_bytes(proc))
            warned += 1
    stats["procedures_given_safety_warnings"] = warned
    old = manifest["version"]
    major, minor, _ = (int(x) for x in old.split("."))
    manifest["version"] = f"{major}.{minor + 1}.0"
    manifest["format_version"] = model.EXTENDED_FORMAT_VERSION
    manifest["tier"] = compute_tier(pids, ecus)
    caps = [c for c in manifest.get("capabilities", []) if c in model.KNOWN_CAPABILITIES]
    for cap in ("ecu_coding", "actuator_test", "reset_services"):
        if cap not in caps:
            caps.append(cap)
    manifest["capabilities"] = caps
    stamp = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    manifest["coverage_note"] = (manifest.get("coverage_note", "").rstrip() +
        f" INSITE coding ({stats['coding']}), actuator ({stats['actuators']}) and reset ({stats['resets']}) records "
        f"added {stamp} as documentation only, with INSITE's preconditions and the shared safety warnings. "
        "Nothing in them can be sent to a vehicle: real-hardware writes need ADR-017, observed addressing and, "
        "for most records, Cummins security access; emissions-related records are never executed.")
    manifest["files"] = []
    for name, obj in (("manifest.json", manifest), ("ecus.json", ecus), ("coding.json", coding),
                      ("actuators.json", actuators), ("resets.json", resets)):
        (out / name).write_bytes(json_bytes(obj))
    report = read("import_report.json", {})
    report["insite_write_records"] = {"insite_root": str(insite), "old_version": old,
                                      "new_version": manifest["version"], "date": stamp, **stats}
    (out / "import_report.json").write_bytes(json_bytes(report))
    gseoem = out / f"{manifest['id']}-{manifest['version']}.gseoem"
    built = build_package(out, gseoem)
    val = validate_path(gseoem)
    result = {"gseoem": str(gseoem), "bytes": built["bytes"], "valid": val.ok, "errors": val.errors[:10],
              "warnings": val.warnings[:10], "tier": manifest["tier"], **report["insite_write_records"]}
    if not val.ok:
        raise SystemExit("cummins package does not validate: " + "; ".join(val.errors[:10]))
    return result


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Add INSITE coding/actuator/reset records (documentation only)")
    ap.add_argument("--insite", type=Path, required=True, help="insite-odx output folder (dataset.json)")
    ap.add_argument("--package", type=Path, default=Path("../../data/oem-packages/cummins"))
    ap.add_argument("--out", type=Path, default=Path("out/cummins-writes"))
    args = ap.parse_args(argv)
    print(json.dumps(merge_writes(args.insite.resolve(), args.package.resolve(), args.out.resolve()), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
