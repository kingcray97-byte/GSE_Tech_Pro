"""Merge the NEXIQ 26.1.1 extraction into the existing OEM package source trees.

This is deliberately a package-schema merge, not an ODX import:

* existing package rows always win for non-null fields;
* new DTC rows fill text/numeric/SPN/FMI gaps and add new codes;
* new ECUs carry the measured CAN/J1939 addressing;
* new PIDs are added up to the 8 MB ``pids.json`` cap, highest-value rows first;
* every family is written to a staging tree, built and validated before it can
  be promoted.

Run from ``tools/oem-packager``; ``--data`` is the NEXIQ 26.1.1 extraction folder::

    python -m oem_packager.merge_extraction \
      --packages ../../data/oem-packages \
      --data <E-tech>/output/nexiq-odx/data \
      --out out/oem-packages-merged
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import sys
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from . import model
from .nexiq import safe_id
from .package import build_package, json_bytes, validate_path
from .source import compute_tier

# The package loader cap is now 64 MiB; keep a small margin.
PID_CAP = 64 * 1024 * 1024
DTC_CAP = 64 * 1024 * 1024
SYSTEM_BY_CLASS = {"P": "powertrain", "B": "body", "C": "chassis", "U": "network"}
PROTOCOL_MAP = {
    "J1939": "j1939", "J1708": "j1708", "J1587": "j1708",
    "OBDII": "obd2", "OBD2": "obd2",
    "ISO15765": "uds", "UDS": "uds", "GMLAN": "manufacturer",
    "KWP2000": "manufacturer", "J1850": "manufacturer", "ALDL": "manufacturer",
}
UNIT_SUFFIXES = (
    ("degc", "°C"), ("deg_c", "°C"), ("degf", "°F"), ("deg_f", "°F"),
    ("kpa", "kPa"), ("mpa", "MPa"), ("psi", "psi"), ("bar", "bar"),
    ("rpm", "rpm"), ("kph", "km/h"), ("mph", "mph"),
    ("volt", "V"), ("msec", "ms"), ("sec", "s"), ("min", "min"),
    ("percent", "%"), ("pct", "%"), ("km", "km"), ("mile", "mi"),
    ("liter", "L"), ("gal", "gal"), ("nm", "Nm"), ("kg", "kg"),
)


def humanize(name: str) -> str:
    s = re.sub(r"^(?:DID|PID|SPID|PPID|CPP|SPN|PGN|RID|LID|PARAMETER|SIGNAL|STATIC)[_ ]+", "", name or "", flags=re.I)
    s = re.sub(r"(?<=[a-z0-9])(?=[A-Z])", " ", s).replace("_", " ")
    return re.sub(r"\s+", " ", s).strip() or (name or "")


def unit_for(name: str) -> str | None:
    low = (name or "").lower()
    for suffix, unit in sorted(UNIT_SUFFIXES, key=lambda x: -len(x[0])):
        if low.endswith(suffix) or low.endswith("_" + suffix):
            return unit
    return None


def system_of(code: str) -> str | None:
    return SYSTEM_BY_CLASS.get((code or "").upper()[:1])


def protocols_of(mod: dict[str, Any]) -> list[str]:
    out: list[str] = []
    for p in mod.get("protocols", []):
        mapped = PROTOCOL_MAP.get(p.upper())
        if mapped and mapped not in out:
            out.append(mapped)
    return out


def to_int(value: Any) -> int | None:
    try:
        return int(str(value), 0)
    except (TypeError, ValueError):
        return None


def _size(obj: Any) -> int:
    return len(json_bytes(obj))


def merge_dtcs(existing: list[dict], new_rows: list[dict], module: str,
               conflicts: list[str]) -> tuple[list[dict], int]:
    by = {str(x.get("display_code", "")).upper(): x for x in existing}
    added = 0
    for d in new_rows:
        code = str(d.get("code") or "").strip()
        if not code:
            continue
        key = code.upper()
        cur = by.get(key)
        if cur is None:
            cur = {
                "display_code": code, "numeric_code": None, "description": None,
                "system": system_of(code), "severity": None,
                "spn": d.get("spn"), "fmi": d.get("fmi"),
                "protocol": "j1939" if (d.get("spn") is not None or d.get("fmi") is not None) else None,
                "source": f"NEXIQ 26.1.1 extraction: {module}",
            }
            by[key] = cur
            added += 1
        if cur.get("description") is None and d.get("description"):
            cur["description"] = d["description"]
        if cur.get("numeric_code") is None and d.get("numeric"):
            cur["numeric_code"] = str(d["numeric"])
        elif cur.get("numeric_code") is not None and d.get("numeric") and str(d["numeric"]) != str(cur["numeric_code"]):
            conflicts.append(f"{code}: existing numeric_code {cur['numeric_code']} kept over {d['numeric']}")
        if cur.get("system") is None and system_of(code):
            cur["system"] = system_of(code)
        if cur.get("spn") is None and d.get("spn") is not None:
            cur["spn"] = d["spn"]
        if cur.get("fmi") is None and d.get("fmi") is not None:
            cur["fmi"] = d["fmi"]
        if cur.get("protocol") is None and (d.get("spn") is not None or d.get("fmi") is not None):
            cur["protocol"] = "j1939"
        if not cur.get("source"):
            cur["source"] = f"NEXIQ 26.1.1 extraction: {module}"
    return list(by.values()), added


def _pid_priority(rec: dict[str, Any]) -> tuple:
    name = rec.get("name") or ""
    has_unit = 1 if unit_for(name) else 0
    family = (rec.get("family") or "").upper()
    main = 1 if family in ("DID", "PID", "SPID", "PPID", "SPN", "RID", "PARAMETER", "SIGNAL") else 0
    no_suffix = 1 if not re.search(r"_\d+$", name) else 0
    has_proto = 1 if rec.get("protocol_id") else 0
    return (has_unit, main, no_suffix, has_proto, -len(name), name.lower())


def merge_pids(existing: list[dict], records: list[dict], module: str,
               cap: int, notes: list[str]) -> tuple[list[dict], int, int]:
    by_name = {str(x.get("name", "")): x for x in existing}
    used = {str(x.get("id", "")) for x in existing}
    candidates = []
    for r in records:
        name = str(r.get("name") or "")
        if not name or name in by_name:
            continue
        candidates.append(r)
    candidates.sort(key=_pid_priority, reverse=True)

    # If the existing file already consumes the cap, do not add a token row.
    if _size(existing) > cap - 200_000:
        notes.append(f"{module}: existing pids.json is at the 8 MB cap; new PIDs skipped")
        return existing, 0, len(candidates)

    current = list(existing)
    added = 0
    batch: list[dict] = []
    def flush() -> bool:
        nonlocal current, added, batch
        if not batch:
            return True
        trial = current + batch
        if _size(trial) <= cap:
            current = trial
            added += len(batch)
            batch = []
            return True
        # Try smaller slices before giving up.
        for take in (50, 20, 5, 1):
            if len(batch) > take:
                trial = current + batch[:take]
                if _size(trial) <= cap:
                    current = trial
                    added += take
                    batch = batch[take:]
                    return flush()
        return False

    for r in candidates:
        name = str(r["name"])
        base = safe_id(name)
        pid = base
        if pid in used:
            digest = hashlib.sha1(name.encode("utf-8")).hexdigest()[:8]
            pid = f"{base[:50]}_{digest}"
            n = 1
            while pid in used:
                pid = f"{base[:50]}_{digest}_{n}"
                n += 1
        used.add(pid)
        batch.append({
            "id": pid,
            "name": name,
            "description": humanize(name),
            "unit": unit_for(name),
            "scaling_kind": "string" if "%s" in (r.get("format") or "") else "linear",
            "scale": None, "offset": None, "enum_values": [], "bits": [],
            "source": f"NEXIQ 26.1.1 extraction: {module}",
        })
        if len(batch) >= 200:
            if not flush():
                break
    if batch:
        flush()
    skipped = len(candidates) - added
    if skipped:
        notes.append(f"{module}: {skipped} new PID row(s) skipped to stay under the 8 MB pids.json cap")
    return current, added, skipped


def merge_ecus(existing: list[dict], module: str, mod: dict[str, Any]) -> tuple[list[dict], int]:
    by = {str(x.get("id", "")).upper(): x for x in existing}
    eid = safe_id(module)
    addr = mod.get("addresses") or {}
    req = addr.get("ISO15765_11BIT_REQUEST") or addr.get("UDS_29BIT_REQUEST") or []
    resp = addr.get("ISO15765_11BIT_RESPONSE") or addr.get("UDS_29BIT_RESPONSE") or []
    source = addr.get("ISO15765_SOURCE_ADDRESS") or addr.get("J1939Addresses") or addr.get("J1587Addresses") or []
    req_id = to_int(req[0]) if req else None
    resp_id = to_int(resp[0]) if resp else None
    src_addr = to_int(source[0]) if source else None
    if req_id is not None and not 0 <= req_id <= 0x1FFFFFFF:
        req_id = None
    if resp_id is not None and not 0 <= resp_id <= 0x1FFFFFFF:
        resp_id = None
    prots = protocols_of(mod)
    cur = by.get(eid.upper())
    if cur is not None:
        for field in ("request_id", "response_id"):
            value = cur.get(field)
            if value is not None and (not isinstance(value, int) or value > 0x1FFFFFFF or value < 0):
                cur[field] = None
    if cur is not None:
        changed = False
        for field, value in (("request_id", req_id), ("response_id", resp_id),
                             ("source_address", src_addr if src_addr is not None and 0 <= src_addr <= 0xFF else None)):
            if cur.get(field) is None and value is not None:
                cur[field] = value
                changed = True
        merged = list(cur.get("protocols", []))
        for p in prots:
            if p not in merged:
                merged.append(p)
                changed = True
        cur["protocols"] = merged
        if req_id is not None and "is_extended" not in cur:
            cur["is_extended"] = req_id > 0x7FF
        if changed:
            cur["source"] = (cur.get("source") or "") + f" || NEXIQ 26.1.1 extraction: {module}"
            return list(by.values()), 0
        return existing, 0
    row = {
        "id": eid,
        "name": mod.get("display_name") or module,
        "description": None,
        "request_id": req_id,
        "response_id": resp_id,
        "target_address": None,
        "source_address": src_addr if src_addr is not None and 0 <= src_addr <= 0xFF else None,
        "protocols": prots,
        "source": f"NEXIQ 26.1.1 extraction: {module}; addressing from OEM maps/LMTCFG",
    }
    if req_id is not None:
        row["is_extended"] = req_id > 0x7FF
    by[eid.upper()] = row
    return list(by.values()), 1


def bump_version(version: str) -> str:
    m = re.match(r"^(\d+)\.(\d+)\.(\d+)$", version or "0.0.0")
    if not m:
        return "0.1.0"
    major, minor, patch = map(int, m.groups())
    return f"{major}.{minor + 1}.0"


def merge_family(fam: dict, packages: Path, data_dir: Path, out_root: Path,
                 cap: int) -> dict[str, Any]:
    fid = fam["id"]
    src = packages / fam["output_dir"].split("/")[-1]
    out = out_root / fam["output_dir"].split("/")[-1]
    if not src.is_dir():
        raise RuntimeError(f"{fid}: package tree not found: {src}")
    if out.exists():
        shutil.rmtree(out)
    shutil.copytree(src, out)
    for p in out.glob("*.gseoem"):
        p.unlink()

    manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    dtcs = json.loads((out / "dtcs.json").read_text(encoding="utf-8"))
    pids = json.loads((out / "pids.json").read_text(encoding="utf-8"))
    ecus = json.loads((out / "ecus.json").read_text(encoding="utf-8"))
    vehicles = json.loads((out / "vehicles.json").read_text(encoding="utf-8")) if (out / "vehicles.json").exists() else []
    services = json.loads((out / "services.json").read_text(encoding="utf-8")) if (out / "services.json").exists() else []

    conflicts: list[str] = []
    notes: list[str] = []
    added_dtcs = added_pids = added_ecus = skipped_pids = 0
    for module in fam["sources"]:
        p = data_dir / f"{module}.json"
        if not p.exists():
            notes.append(f"{module}: extraction JSON missing")
            continue
        mod = json.loads(p.read_text(encoding="utf-8"))
        dtcs, n = merge_dtcs(dtcs, mod.get("dtcs", []), module, conflicts)
        added_dtcs += n
        pids, n, skipped = merge_pids(pids, mod.get("records", []), module, cap, notes)
        added_pids += n
        skipped_pids += skipped
        ecus, n = merge_ecus(ecus, module, mod)
        added_ecus += n

    if _size(dtcs) > DTC_CAP:
        raise RuntimeError(f"{fid}: merged dtcs.json is over the 8 MB cap")

    old_version = manifest.get("version", "0.1.0")
    new_version = bump_version(old_version)
    manifest["version"] = new_version
    manifest["tier"] = compute_tier(pids, ecus)
    caps = list(manifest.get("capabilities", []))
    if dtcs and "read_dtc" not in caps:
        caps.append("read_dtc")
    if pids and "live_data" not in caps:
        caps.append("live_data")
    manifest["capabilities"] = caps
    stamp = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    src_note = (f"; merged NEXIQ 26.1.1 extraction ({stamp}): "
                f"+{added_dtcs} DTC, +{added_pids} PID, +{added_ecus} ECU")
    manifest["source"] = (manifest.get("source", "").rstrip(".") + src_note + ".").strip()
    manifest["coverage_note"] = (manifest.get("coverage_note", "").rstrip() +
                                 " Merged 26.1.1 extraction rows retain source-labelled DTC text and "
                                 "measured layout but do not add verified vehicle fitment; PID scaling/units "
                                 "are only those supported by the source name.")
    manifest["files"] = []
    (out / "manifest.json").write_bytes(json_bytes(manifest))
    (out / "dtcs.json").write_bytes(json_bytes(dtcs))
    (out / "pids.json").write_bytes(json_bytes(pids))
    (out / "ecus.json").write_bytes(json_bytes(ecus))
    (out / "vehicles.json").write_bytes(json_bytes(vehicles))
    (out / "services.json").write_bytes(json_bytes(services))
    report = {
        "family": fid, "old_version": old_version, "new_version": new_version,
        "added_dtcs": added_dtcs, "added_pids": added_pids, "added_ecus": added_ecus,
        "skipped_pids": skipped_pids, "conflicts": conflicts, "notes": notes,
        "counts": {"dtcs": len(dtcs), "pids": len(pids), "ecus": len(ecus)},
    }
    report_dir = out_root / "reports"
    report_dir.mkdir(parents=True, exist_ok=True)
    (report_dir / f"{fid}.json").write_bytes(json_bytes(report))
    gseoem = out / f"{fid}-{new_version}.gseoem"
    built = build_package(out, gseoem)
    validation = validate_path(gseoem)
    report["gseoem"] = str(gseoem)
    report["bytes"] = built["bytes"]
    report["validation_ok"] = validation.ok
    report["validation_errors"] = validation.errors
    report["validation_warnings"] = validation.warnings
    (report_dir / f"{fid}.json").write_bytes(json_bytes(report))
    if not validation.ok:
        raise RuntimeError(f"{fid}: merged package does not validate: " + "; ".join(validation.errors))
    return report


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Merge NEXIQ extraction data into OEM package source trees")
    ap.add_argument("--packages", type=Path, default=Path("../../data/oem-packages"))
    ap.add_argument("--data", type=Path, required=True, help="NEXIQ 26.1.1 extraction folder (output/nexiq-odx/data)")
    ap.add_argument("--out", type=Path, default=Path("out/oem-packages-merged"))
    ap.add_argument("--families", type=Path, default=Path("../../data/oem-packages/families.json"))
    ap.add_argument("--only", default=None, help="comma-separated family ids")
    ap.add_argument("--pid-cap", type=int, default=PID_CAP)
    args = ap.parse_args(argv)
    packages = args.packages.resolve()
    data_dir = args.data.resolve()
    out_root = args.out.resolve()
    table = json.loads(args.families.resolve().read_text(encoding="utf-8"))
    only = {x.strip() for x in args.only.split(",")} if args.only else None
    out_root.mkdir(parents=True, exist_ok=True)
    reports = []
    failures = []
    for fam in table["families"]:
        if only and fam["id"] not in only:
            continue
        try:
            reports.append(merge_family(fam, packages, data_dir, out_root, args.pid_cap))
            r = reports[-1]
            print(f"{fam['id']}: {r['old_version']} -> {r['new_version']}  "
                  f"dtc {r['counts']['dtcs']}  pid {r['counts']['pids']}  ecu {r['counts']['ecus']}  "
                  f"skip {r['skipped_pids']}  {r['bytes']} bytes  valid={r['validation_ok']}", flush=True)
        except Exception as exc:
            failures.append({"family": fam["id"], "error": f"{type(exc).__name__}: {exc}"})
            print(f"{fam['id']}: FAIL {type(exc).__name__}: {exc}", flush=True)
    summary = {"generated_utc": datetime.now(timezone.utc).isoformat(),
               "reports": reports, "failures": failures}
    (out_root / "merge_summary.json").write_bytes(json_bytes(summary))
    print(f"merged {len(reports)} family/families, {len(failures)} failure(s) -> {out_root}")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
