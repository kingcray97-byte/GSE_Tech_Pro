"""Merge a Cummins INSITE 8.8 extraction (``tools/insite-odx`` output) into the ``cummins`` package tree.

Read side only. What goes in:

* DTCs from the FIS service-manual parse (``cache/fis_faults.json``): one ``SPN s FMI f`` row per J1939
  SPN/FMI (the app's J1939 display code, ``DtcCodes.J1939``) and one ``Cummins FC <code>`` row per Cummins
  fault code. Text is the manual's own title, lamp, reason and section text, cited by manual and page.
* PIDs from the INSITE DID dictionary (measurement and identification DIDs only) and the ICL live-data
  tokens. Scale and offset are written only when the DID's raw width, sign, resolution and engineering
  range agree; otherwise they stay null. Units are written only where the source names one.
* The 52 INSITE module variants as ECUs (no addressing: INSITE does not publish CAN ids) and the 364
  engine programmes as component-level vehicle entries.

What stays out: coding, actuator and reset DIDs, write services and the INSITE special-feature state
machines. They change the engine and need a safety-gated, evidence-backed template first.

Run from ``tools/oem-packager``::

    python -m oem_packager.insite --insite <E-tech>/output/insite-odx \
        --package ../../data/oem-packages/cummins --out out/cummins-insite
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from . import model
from .package import build_package, json_bytes, validate_path
from .source import compute_tier

SECTION_ORDER = (
    "Circuit Description",
    "Component Location",
    "Conditions for Running the Diagnostics",
    "Conditions for Setting the Fault Codes",
    "Action Taken When the Fault Code is Active",
    "Conditions for Clearing the Fault Code",
    "Shop Talk",
)
PID_KINDS = ("measurement", "identification")
NL = "\n"
MAX_APPLICATIONS_LISTED = 8


def _int(value: Any) -> int | None:
    try:
        return int(str(value).strip())
    except (TypeError, ValueError):
        return None


def _code_key(code: str) -> tuple:
    n = _int(code)
    return (0, n, code) if n is not None else (1, 0, code)


def _clean(text: Any) -> str | None:
    if not isinstance(text, str):
        return None
    text = re.sub(r"\s+", " ", text).strip()
    return text or None


# Navigation pages the FIS parse records as fault rows; they carry no fault text.
NAV_TITLES = frozenset({"welcome", "fault code path selection"})


def _title(row: dict) -> str | None:
    title = _clean(row.get("title"))
    if title:
        title = title.lstrip("- ").strip() or None
    if title and title.lower() in NAV_TITLES:
        return None
    return title


def _lamp(row: dict) -> str | None:
    lamp = _clean(row.get("lamp"))
    return None if not lamp or lamp.lower() == "none" else lamp


def _is_fault_page(row: dict) -> bool:
    return bool(_title(row) or _clean(row.get("reason")) or any(_clean(v) for v in (row.get("sections") or {}).values()))


def _richness(row: dict) -> tuple:
    sections = row.get("sections") or {}
    return (1 if _title(row) else 0, 1 if _lamp(row) else 0,
            sum(1 for s in SECTION_ORDER if _clean(sections.get(s))), len(json.dumps(sections)))


def _manual(row: dict) -> str:
    return _clean(row.get("manual")) or _clean(row.get("fis_id")) or "Cummins FIS manual"


def _citation(row: dict) -> str:
    page = row.get("source_file") or "page not recorded"
    return f"Cummins FIS service manual {_manual(row)}, {page} (INSITE 8.8 FIS .chm)"


# DTCs ------------------------------------------------------------------------------------------

def _meaning_key(row: dict) -> str:
    # The SPN/FMI identifies the fault; titles vary in wording between manuals. Fall back to the title.
    p = _spn_fmi(row)
    return f"spn {p[0]} fmi {p[1]}" if p else (_title(row) or "").lower()


def _meanings(rows: list[dict]) -> list[list[dict]]:
    """Group a code's manual pages by fault: Cummins reuses code numbers across modules (ECM vs aftertreatment
    monitor, for example), so one number can have several unrelated meanings. Most-documented first."""
    groups: dict[str, list[dict]] = defaultdict(list)
    for r in rows:
        groups[_meaning_key(r)].append(r)
    if len(groups) > 1:
        groups.pop("", None)  # untitled pages add nothing when titled ones exist
    return sorted(groups.values(), key=lambda g: (-len({_manual(r) for r in g}), _meaning_key(g[0])))


_PAGE_CODE_RE = re.compile(r"fc[-_]?0*(\d+)[a-z]*\.htm$", re.I)


def _page_agrees(row: dict) -> bool:
    """False when the FIS page file names a different fault number than the row's code. The parse sometimes
    pairs one page's header (code/SPN) with a neighbouring page's body; those rows are dropped."""
    m = _PAGE_CODE_RE.search(row.get("source_file") or "")
    if not m:
        return True
    digits = re.sub(r"\D", "", row.get("code") or "").lstrip("0") or "0"
    return m.group(1) == digits


def _fmi(value: Any) -> int | None:
    # FIS writes "4/4" (J1939 FMI / J1587 FMI); the first number is the J1939 FMI.
    return _int(str(value).split("/")[0]) if value is not None else None


def _spn_fmi(row: dict) -> tuple[int, int] | None:
    spn, fmi = _int(row.get("spn")), _fmi(row.get("fmi"))
    if spn is not None and fmi is not None and 0 <= spn <= 524287 and 0 <= fmi <= 31:
        return spn, fmi
    return None


def _code_text(code: str, rows: list[dict]) -> tuple[str, dict]:
    """Description for one meaning of a Cummins fault code, from its most complete manual page."""
    rep = max(rows, key=_richness)
    sections = rep.get("sections") or {}
    parts = []
    title = _title(rep)
    parts.append(f"Cummins fault code {code}: {title}." if title else f"Cummins fault code {code}.")
    if _lamp(rep):
        parts.append(f"Lamp: {_lamp(rep)}.")
    reason = _clean(rep.get("reason"))
    if reason and reason != title:
        parts.append(reason)
    for name in SECTION_ORDER:
        body = _clean(sections.get(name))
        if body:
            parts.append(f"{name}: {body}")
    manuals = sorted({_manual(r) for r in rows})
    shown = ", ".join(manuals[:MAX_APPLICATIONS_LISTED])
    more = f" and {len(manuals) - MAX_APPLICATIONS_LISTED} more" if len(manuals) > MAX_APPLICATIONS_LISTED else ""
    parts.append(f"Text from {_manual(rep)}. Listed in {len(manuals)} FIS manual(s): {shown}{more}. "
                 "Section text can differ between engines: follow the manual for the engine being repaired.")
    return "\n\n".join(parts), rep


def build_dtcs(fis: list[dict]) -> tuple[list[dict], dict[str, int]]:
    by_code: dict[str, list[dict]] = defaultdict(list)
    dropped = 0
    for row in fis:
        code = _clean(row.get("code"))
        if not code:
            continue
        if not _is_fault_page(row):
            continue
        if not _page_agrees(row):
            dropped += 1
            continue
        by_code[code].append(row)

    code_rows: list[dict] = []
    multi_meaning = 0
    for code in sorted(by_code, key=_code_key):
        groups = _meanings(by_code[code])
        text, rep = _code_text(code, groups[0])
        spns = {p for g in groups for p in (_spn_fmi(r) for r in g) if p}
        if len(groups) > 1:
            multi_meaning += 1
            lines = []
            for g in groups:
                g_rep = max(g, key=_richness)
                g_spns = sorted({p for p in (_spn_fmi(r) for r in g) if p})
                tag = ", ".join(f"SPN {s} FMI {f}" for s, f in g_spns[:3]) or "no SPN/FMI"
                lamp = f", {_lamp(g_rep)} lamp" if _lamp(g_rep) else ""
                lines.append(f"- {_title(g_rep) or 'untitled'} ({tag}{lamp}; {len({_manual(r) for r in g})} manual(s))")
            text = (f"Cummins fault code {code} has {len(groups)} different meanings depending on the module and "
                    f"engine. Check the code against the module that reported it:{NL}"
                    + NL.join(lines)
                    + f"{NL}{NL}Details for the most documented meaning:{NL}{NL}" + text)
        single = next(iter(spns)) if len(spns) == 1 and len(groups) == 1 else (None, None)
        code_rows.append({
            "display_code": f"Cummins FC {code}",
            "numeric_code": code,
            "description": text,
            "system": None,
            "severity": _lamp(rep) if len(groups) == 1 else None,
            "spn": single[0],
            "fmi": single[1],
            "protocol": "j1939" if single[0] is not None else None,
            "source": _citation(rep),
        })

    # SPN/FMI rows: only the manual pages that state this SPN/FMI.
    by_spn: dict[tuple[int, int], list[dict]] = defaultdict(list)
    for code, rows in by_code.items():
        for r in rows:
            p = _spn_fmi(r)
            if p:
                by_spn[p].append(r)

    spn_rows: list[dict] = []
    for (spn, fmi) in sorted(by_spn):
        rows = by_spn[(spn, fmi)]
        per_code: dict[str, list[dict]] = defaultdict(list)
        for r in rows:
            per_code[_clean(r.get("code"))].append(r)
        codes = sorted(per_code, key=_code_key)
        primary = max(codes, key=lambda c: (len({_manual(r) for r in per_code[c]}), -_code_key(c)[1]))
        best_group = _meanings(per_code[primary])[0]
        text, rep = _code_text(primary, best_group)
        if len(codes) > 1:
            others = "; ".join(f"{c}: {_title(max(per_code[c], key=_richness)) or 'no title'}"
                               for c in codes if c != primary)
            text = (f"SPN {spn} FMI {fmi} is reported as Cummins fault code {primary} or, depending on the engine "
                    f"and calibration, as: {others}.{NL}{NL}" + text)
        spn_rows.append({
            "display_code": f"SPN {spn} FMI {fmi}",
            "numeric_code": primary,
            "description": text,
            "system": None,
            "severity": _lamp(rep),
            "spn": spn,
            "fmi": fmi,
            "protocol": "j1939",
            "source": _citation(rep),
        })
    return spn_rows + code_rows, {"fault_codes": len(code_rows), "spn_fmi": len(spn_rows),
                                  "multi_meaning_codes": multi_meaning, "fis_rows": len(fis),
                                  "fis_rows_dropped_page_mismatch": dropped}


# PIDs ------------------------------------------------------------------------------------------

def _did_scaling(did: dict) -> tuple[float | None, float | None, str]:
    """Scale/offset only when raw width, sign, resolution and engineering range agree."""
    if did.get("datatype") not in ("Fixed point", "Integer"):
        return None, None, "no linear scaling in the source"
    n = did.get("data_length")
    res = did.get("resolution") or (1.0 if did.get("datatype") == "Integer" else None)
    lo, hi = did.get("engr_min"), did.get("engr_max")
    if not isinstance(n, int) or not 1 <= n <= 8 or not res or lo is None or hi is None:
        return None, None, "width, resolution or range missing"
    signed = did.get("sign") == "S"
    raw_lo = -(1 << (8 * n - 1)) if signed else 0
    raw_hi = (1 << (8 * n - 1)) - 1 if signed else (1 << (8 * n)) - 1
    offset = lo - raw_lo * res
    if abs(offset) < res:  # float noise from the dictionary's rounded limits
        offset = 0.0
    top = raw_hi * res + offset
    tol = max(2 * res, 1e-9 * abs(hi))
    if abs(top - hi) <= tol:
        return res, offset, "range confirms scale and offset"
    # A display limit inside the raw range is fine when the offset is zero (signed or unsigned-from-zero).
    if abs(offset) <= tol and lo >= raw_lo * res - tol and hi <= top + tol:
        return res, 0.0, "range inside raw span, zero offset"
    return None, None, "range does not confirm scale/offset"


def build_pids(dataset: dict, existing: list[dict], ecu_by_module: dict[int, str]) -> tuple[list[dict], dict]:
    used = {str(p.get("id")) for p in existing}
    names = {str(p.get("name") or "").strip().lower() for p in existing}
    out = list(existing)
    stats = {"dids": 0, "dids_scaled": 0, "dids_enum": 0, "tokens": 0, "skipped_kinds": 0,
             "skipped_types": 0}

    for did in dataset.get("dids", []):
        if did.get("kind") not in PID_KINDS:
            stats["skipped_kinds"] += 1
            continue
        number = did.get("did")
        if not isinstance(number, int) or not 0 <= number <= 0xFFFF:
            continue
        dtype = did.get("datatype")
        if dtype in ("Table", "Structure", "Array", "Block", "Y-Axis"):
            stats["skipped_types"] += 1
            continue
        pid_id = f"did_{number:04x}"
        if pid_id in used:
            continue
        used.add(pid_id)
        scale, offset, why = _did_scaling(did)
        kind = "linear"
        enum_values = []
        if dtype == "String":
            kind = "string"
        elif did.get("enum_values"):
            kind = "enumeration"
            enum_values = [{"value": e["value"], "name": str(e.get("label") or e["value"])}
                           for e in did["enum_values"] if isinstance(e.get("value"), int)]
            if not enum_values:
                kind = "linear"
        desc = [_clean(did.get("ffs_name")) or _clean(did.get("name")) or pid_id]
        desc.append(f"{dtype or 'Unknown type'}, {did.get('data_length') or '?'} byte(s); {why}.")
        if did.get("unit_raw") and not did.get("unit"):
            desc.append(f"Unit not named in the source (INSITE unit family {did['unit_raw']}).")
        if did.get("security_domain"):
            desc.append(f"Security domain {did['security_domain']}.")
        if did.get("restricted_uses"):
            desc.append(f"INSITE restricted uses: {did['restricted_uses']}.")
        modules = [m for m in did.get("modules") or [] if m in ecu_by_module]
        row = {
            "id": pid_id,
            "name": _clean(did.get("name")) or pid_id,
            "description": " ".join(desc),
            "unit": did.get("unit") or None,
            "scaling_kind": kind,
            "scale": scale,
            "offset": offset,
            "enum_values": enum_values,
            "bits": [],
            "source": f"Cummins INSITE 8.8 PCL CBF DID dictionary: DID 0x{number:04X}"
                      + (f" (legacy {did['legacy']})" if did.get("legacy") is not None else ""),
            "service": 0x22,
            "identifier": number,
        }
        if len(modules) == 1:
            row["ecu_id"] = ecu_by_module[modules[0]]
        n = did.get("data_length")
        if isinstance(n, int) and 1 <= n <= 8 and kind != "string":
            row["bit_length"] = n * 8
        if did.get("sign") in ("S", "U") and kind == "linear":
            row["is_signed"] = did["sign"] == "S"
        out.append(row)
        names.add(row["name"].lower())
        stats["dids"] += 1
        stats["dids_scaled"] += 1 if scale is not None else 0
        stats["dids_enum"] += 1 if kind == "enumeration" else 0

    for tok in dataset.get("live", []):
        name = _clean(tok.get("name"))
        token = tok.get("token")
        if not name or not isinstance(token, int) or name.lower() in names:
            continue
        pid_id = f"insite_tok_{token}"
        if pid_id in used:
            continue
        used.add(pid_id)
        names.add(name.lower())
        has_scale = isinstance(tok.get("scale"), (int, float)) and not isinstance(tok.get("scale"), bool)
        out.append({
            "id": pid_id,
            "name": name,
            "description": name,
            "unit": tok.get("unit") or None,
            "scaling_kind": "linear",
            "scale": tok["scale"] if has_scale else None,
            "offset": tok.get("offset") if has_scale and isinstance(tok.get("offset"), (int, float)) else None,
            "enum_values": [],
            "bits": [],
            "source": f"Cummins INSITE 8.8 ICL live-data token {token}",
        })
        stats["tokens"] += 1
    return out, stats


# ECUs and vehicles -----------------------------------------------------------------------------

def build_ecus(dataset: dict, existing: list[dict]) -> tuple[list[dict], dict[int, str]]:
    out = list(existing)
    used = {str(e.get("id")) for e in existing}
    by_module: dict[int, str] = {}
    for mod in dataset.get("modules", []):
        mid = mod.get("id")
        if not isinstance(mid, int):
            continue
        eid = f"insite_module_{mid}"
        by_module[mid] = eid
        if eid in used:
            continue
        used.add(eid)
        out.append({
            "id": eid,
            "name": _clean(mod.get("name")) or eid,
            "description": f"INSITE module variant {mid} ({mod.get('file')}); {mod.get('tokens')} live-data tokens.",
            "request_id": None,
            "response_id": None,
            "target_address": None,
            "source_address": None,
            "protocols": [],
            "source": f"Cummins INSITE 8.8 ICLDF module header {mod.get('file')}; CAN addressing is not published "
                      f"in the readable INSITE data ({model.TODO_SPEC})",
        })
    return out, by_module


def build_vehicles(dataset: dict, existing: list[dict], ecu_by_module: dict[int, str]) -> list[dict]:
    out = list(existing)
    seen = {(v.get("make"), v.get("model"), v.get("engine")) for v in existing}
    for veh in dataset.get("vehicles", []):
        model_name = _clean(veh.get("model"))
        if not model_name:
            continue
        key = ("Cummins", model_name, _clean(veh.get("engine")))
        if key in seen:
            continue
        seen.add(key)
        out.append({
            "year": None,
            "make": "Cummins",
            "model": model_name,
            "region": "heavy_duty",
            "engine": _clean(veh.get("engine")),
            "ecu_ids": [ecu_by_module[m] for m in veh.get("module_ids") or [] if m in ecu_by_module],
            "source": "Cummins INSITE 8.8 CalSelectConfig.dat engine programme; component-level engine entry, "
                      "not an OEM vehicle application",
        })
    return out


# Package ---------------------------------------------------------------------------------------

def bump_minor(version: str) -> str:
    m = re.match(r"^(\d+)\.(\d+)\.(\d+)$", version or "")
    if not m:
        raise ValueError(f"bad version {version!r}")
    return f"{int(m.group(1))}.{int(m.group(2)) + 1}.0"


COVERAGE_NOTE = (
    "Cummins engine reference merged from the NEXIQ ODX/26.1.1 data and a Cummins INSITE 8.8 extraction. "
    "DTC rows are the Cummins FIS service-manual text (title, lamp, reason, circuit, set/clear conditions, "
    "shop talk), keyed both as 'SPN s FMI f' and as 'Cummins FC <code>', each cited by manual and page; "
    "section text is taken from one manual per code and can differ between engines, so follow the manual "
    "for the engine being repaired. PIDs include INSITE measurement/identification DIDs (UDS 0x22 "
    "identifiers) with scale/offset only where the source range confirms them, and ICL live-data token names; "
    "most INSITE DIDs name no unit. INSITE publishes no per-ECU CAN request/response ids, so the module "
    "ECUs are unaddressed. Coding, actuator, reset and write services are not included. Engine programme "
    "entries are component-level and do not establish host-vehicle fitment; a truck of another make does "
    "not match this package merely because it has a Cummins engine. TODO: needs spec from manual: ECU "
    "addressing, units for most DIDs, safety-gated service templates and verified model/year coverage."
)


def merge(insite: Path, package: Path, out: Path) -> dict:
    dataset = json.loads((insite / "dataset.json").read_text(encoding="utf-8"))
    fis = json.loads((insite / "cache" / "fis_faults.json").read_text(encoding="utf-8"))
    if out.exists():
        shutil.rmtree(out)
    shutil.copytree(package, out)
    for p in out.glob("*.gseoem"):
        p.unlink()

    read = lambda name, default: (json.loads((out / name).read_text(encoding="utf-8"))
                                  if (out / name).exists() else default)
    manifest = read("manifest.json", {})
    old_dtcs = read("dtcs.json", [])
    if old_dtcs:
        raise SystemExit("cummins dtcs.json is not empty; this merge expects the code-less NEXIQ base")
    ecus, ecu_by_module = build_ecus(dataset, read("ecus.json", []))
    dtcs, dtc_stats = build_dtcs(fis)
    pids, pid_stats = build_pids(dataset, read("pids.json", []), ecu_by_module)
    vehicles = build_vehicles(dataset, read("vehicles.json", []), ecu_by_module)

    old_version = manifest["version"]
    manifest["version"] = bump_minor(old_version)
    manifest["tier"] = compute_tier(pids, ecus)
    caps = [c for c in manifest.get("capabilities", []) if c in model.KNOWN_CAPABILITIES]
    for cap in ("read_dtc", "live_data"):
        if cap not in caps:
            caps.append(cap)
    manifest["capabilities"] = caps
    stamp = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    manifest["source"] = (manifest.get("source", "").rstrip(".") +
                          f"; merged Cummins INSITE 8.8 extraction ({stamp}): FIS service-manual fault text, "
                          "PCL CBF DID dictionary, ICL live-data tokens, module variants and engine programmes; "
                          "no vendor binaries or manuals bundled.")
    manifest["coverage_note"] = COVERAGE_NOTE
    manifest["files"] = []

    for name, obj in (("manifest.json", manifest), ("dtcs.json", dtcs), ("pids.json", pids),
                      ("ecus.json", ecus), ("vehicles.json", vehicles)):
        (out / name).write_bytes(json_bytes(obj))

    report = read("import_report.json", {})
    report["insite_merge"] = {
        "insite_root": str(insite), "old_version": old_version, "new_version": manifest["version"],
        **dtc_stats, **pid_stats, "ecus": len(ecus), "vehicles": len(vehicles),
        "excluded": "coding/actuator/reset DIDs, write services, special-feature state machines",
    }
    (out / "import_report.json").write_bytes(json_bytes(report))

    gseoem = out / f"{manifest['id']}-{manifest['version']}.gseoem"
    built = build_package(out, gseoem)
    validation = validate_path(gseoem)
    result = {"gseoem": str(gseoem), "bytes": built["bytes"], "valid": validation.ok,
              "errors": validation.errors, "warnings": len(validation.warnings),
              "counts": {"dtcs": len(dtcs), "pids": len(pids), "ecus": len(ecus), "vehicles": len(vehicles)},
              **report["insite_merge"]}
    if not validation.ok:
        raise SystemExit("cummins package does not validate: " + "; ".join(validation.errors[:10]))
    return result


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Merge a Cummins INSITE extraction into the cummins package tree")
    ap.add_argument("--insite", type=Path, required=True, help="insite-odx output folder (dataset.json, cache/)")
    ap.add_argument("--package", type=Path, default=Path("../../data/oem-packages/cummins"))
    ap.add_argument("--out", type=Path, default=Path("out/cummins-insite"))
    args = ap.parse_args(argv)
    result = merge(args.insite.resolve(), args.package.resolve(), args.out.resolve())
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
