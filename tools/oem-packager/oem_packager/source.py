"""Source trees: one NEXIQ family import, and the merge of families into one package.

A *source tree* is the unpacked package layout (ADR-015 section 1) with a ``manifest.json`` whose ``files``
list is still empty. ``build`` in :mod:`oem_packager.package` turns it into a ``.gseoem``.

Developer-only extras (``import_report.json``, ``COVERAGE.md``) sit beside the tree and are excluded
from packages.
"""

from __future__ import annotations

import json
from collections import Counter
from pathlib import Path

from . import model, nexiq
from .package import json_bytes


def _read_json(path: Path, default):
    if not path.is_file():
        return default
    return json.loads(path.read_text(encoding="utf-8"))


def load_tree(src: Path) -> dict:
    """Read the JSON content of a source tree (developer-side, not validated here)."""
    return {
        "manifest": _read_json(src / model.MANIFEST_NAME, {}),
        "ecus": _read_json(src / "ecus.json", []),
        "dtcs": _read_json(src / "dtcs.json", []),
        "pids": _read_json(src / "pids.json", []),
        "services": _read_json(src / "services.json", []),
        "vehicles": _read_json(src / "vehicles.json", []),
        **{name: _read_json(src / name, None) for name in model.EXTENDED_JSON},
        "report": _read_json(src / "import_report.json", {}),
    }


def compute_tier(pids: list[dict], ecus: list[dict]) -> int:
    """Highest tier the *content* supports (ADR-015 section 4). Never asserted by hand.

    Tier 1 needs PID units. Tier 2 needs units and ECU addressing. Tier 3 would need procedures or
    service templates, which the NEXIQ data does not provide, so this packager never reaches it.
    """
    has_units = any(p.get("unit") for p in pids)
    addressed = any(e.get("request_id") is not None for e in ecus)
    if has_units and addressed:
        return 2
    if has_units:
        return 1
    return 0


def tcm_ecu(protocols: list[str], family_label: str) -> dict:
    """Placeholder transmission-control ECU. Addressing is null: the NEXIQ data has none."""
    return {
        "id": model.TCM_ECU_ID,
        "name": model.TCM_ECU_NAME,
        "description": f"Placeholder for the Allison transmission control module. {model.TODO_SPEC} (CAN ids, J1939 addresses).",
        "request_id": None,
        "response_id": None,
        "target_address": None,
        "source_address": None,
        "protocols": list(protocols),
        "source": f"NEXIQ {family_label}: protocol token(s) only; addressing {model.TODO_SPEC}",
    }


def build_manifest(*, package_id: str, name: str, version: str, tier: int, make: str, region: str,
                   priority: int, protocols: list[str], source: str, coverage_note: str) -> dict:
    return {
        "format_version": model.SCHEMA_FORMAT_VERSION,
        "id": package_id,
        "name": name,
        "version": version,
        "engine_api_min": model.ENGINE_API_MIN,
        "engine_api_max": model.ENGINE_API_MAX,
        "tier": tier,
        "match": {
            "makes": [make],
            "year_min": None,
            "year_max": None,
            "regions": [region],
            "protocols": list(protocols),
            "ecu_ids": [],
        },
        "priority": priority,
        "capabilities": ["read_dtc"],
        "files": [],
        "source": source,
        "coverage_note": coverage_note,
    }


def apply_extended_manifest(manifest: dict, extended: dict[str, list]) -> None:
    """Set format_version 2 and request each section's capability when a format-2 section is present.

    The section's default capability and each record's own ``required_capability`` are requested. Without any
    section the manifest is left alone, so format-1 packages stay byte-identical.
    """
    present = {name: recs for name, recs in extended.items() if recs}
    if not present:
        return
    manifest["format_version"] = model.EXTENDED_FORMAT_VERSION
    caps = list(manifest.get("capabilities", []))
    for name, recs in present.items():
        wanted = [model.SECTION_CAPABILITY[name]] if name in model.SECTION_CAPABILITY else []
        wanted += [r["required_capability"] for r in recs if r.get("required_capability")]
        for cap in wanted:
            if cap not in caps:
                caps.append(cap)
    manifest["capabilities"] = caps


def write_tree(out_dir: Path, *, manifest: dict, ecus: list, dtcs: list, pids: list, services: list,
               vehicles: list, extras: dict[str, bytes] | None = None,
               extended: dict[str, list] | None = None) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / model.MANIFEST_NAME).write_bytes(json_bytes(manifest))
    (out_dir / "ecus.json").write_bytes(json_bytes(ecus))
    (out_dir / "dtcs.json").write_bytes(json_bytes(dtcs))
    (out_dir / "pids.json").write_bytes(json_bytes(pids))
    (out_dir / "services.json").write_bytes(json_bytes(services))
    (out_dir / "vehicles.json").write_bytes(json_bytes(vehicles))
    for name in model.EXTENDED_JSON:
        recs = (extended or {}).get(name)
        target = out_dir / name
        if recs:
            target.write_bytes(json_bytes(recs))
        elif target.exists():
            target.unlink()  # a stale section from an earlier run must not leak into the package
    for name, data in (extras or {}).items():
        (out_dir / name).write_bytes(data)


def _coverage_line(stats: dict) -> str:
    conf = stats["dtc_confidence"]
    return (
        f"DTCs: {stats['dtc_total']} display codes, {stats['dtc_described']} with a description "
        f"({conf.get('corroborated', 0)} corroborated, {conf.get('single', 0)} single adjacent text, "
        f"{conf.get('conflicting', 0)} conflicting left null, {conf.get('none', 0)} no text). "
        f"PIDs: {stats['pid_total']} names, {stats['pid_units']} with units, "
        f"{stats['pid_range_hints']} with a BIN range hint (order inferred). "
        f"ECU: TCM placeholder, addressing null. Services: none. "
        f"Vehicles: {stats['vehicles']} component-level transmission entries (not OEM vehicle applications)."
    )


def coverage_note(stats: dict, tier: int) -> str:
    return (
        f"Tier {tier}: " + _coverage_line(stats) + " "
        f"{model.TODO_SPEC}: CAN addressing, UDS DIDs, request templates, scaling/units for PIDs, "
        "procedures, actuator tests, SPN/FMI for DTCs, and vehicle model/year rows."
    )


def component_vehicle(make: str, model_name: str, region: str, ecu_ids: list[str], family_label: str) -> dict:
    """A component-level entry: a transmission family, not an OEM vehicle application (year/engine unknown)."""
    return {
        "year": None,
        "make": make,
        "model": model_name,
        "region": region,
        "engine": None,
        "ecu_ids": list(ecu_ids),
        "source": (f"NEXIQ {family_label}: transmission family '{model_name}' (component-level entry, "
                   "not an OEM vehicle application; year and engine TODO: needs spec from manual)"),
    }


def import_nexiq(*, bin_path: Path | None, en_path: Path | None, out_dir: Path, package_id: str, name: str,
                 version: str, make: str, region: str, priority: int, parsers, model_name: str | None = None) -> dict:
    """Import one NEXIQ BIN (+ optional EN) into a single-family source tree at ``out_dir``."""
    bin_cls, en_cls = parsers
    if bin_path is None and en_path is None:
        raise ValueError("import needs --bin and/or --en")

    bin_strings: list[str] = []
    protocols_tokens: list[str] = []
    if bin_path is not None:
        bin_parser = bin_cls(str(bin_path))
        bin_strings = [s["value"] for s in bin_parser.strings]
        protocols_tokens = list(bin_parser.protocols or [])
    en_strings: list[str] = []
    if en_path is not None:
        en_strings = [s["value"] for s in en_cls(str(en_path)).strings]

    label_parts = [p.name for p in (bin_path, en_path) if p is not None]
    label = " + ".join(label_parts)

    protocols = []
    for token in protocols_tokens:
        wire = model.NEXIQ_PROTOCOL_TOKENS.get(token)
        if wire and wire not in protocols:
            protocols.append(wire)

    findings = nexiq.extract_dtc_findings(text_strings=en_strings or bin_strings, code_strings=bin_strings)
    system = "powertrain" if "POWERTRAIN_DTC" in bin_strings else None
    dtcs = [nexiq.dtc_record(f, label, system) for f in findings]
    dtcs.sort(key=lambda d: d["display_code"])

    pid_source = bin_strings or en_strings
    pid_findings = nexiq.extract_pid_findings(pid_source)
    pids = sorted((nexiq.pid_record(f, label) for f in pid_findings), key=lambda p: p["id"])

    ecus = [tcm_ecu(protocols, label)]
    tier = compute_tier(pids, ecus)
    model_name = model_name or name
    vehicles = [component_vehicle(make, model_name, region, [model.TCM_ECU_ID], label)]
    stats = _stats(dtcs, pids, {f.display_code: f.confidence for f in findings}, len(vehicles))
    manifest = build_manifest(
        package_id=package_id, name=name, version=version, tier=tier, make=make, region=region,
        priority=priority, protocols=protocols,
        source=f"NEXIQ eTechnician VehicleData (developer-side import, {label}); no vendor binaries bundled",
        coverage_note=coverage_note(stats, tier),
    )
    report = {
        "kind": "family",
        "package_id": package_id,
        "sources": label_parts,
        "bin_protocol_tokens": protocols_tokens,
        "dtc_confidence": {f.display_code: f.confidence for f in findings},
        "stats": stats,
        "tier": tier,
    }
    write_tree(out_dir, manifest=manifest, ecus=ecus, dtcs=dtcs, pids=pids, services=[], vehicles=vehicles,
               extras={"import_report.json": json_bytes(report)})
    return report


def _stats(dtcs: list[dict], pids: list[dict], confidence: dict[str, str], vehicles: int = 0) -> dict:
    conf_counts = Counter(confidence.get(d["display_code"], "none") for d in dtcs)
    return {
        "vehicles": vehicles,
        "dtc_total": len(dtcs),
        "dtc_described": sum(1 for d in dtcs if d.get("description")),
        "dtc_confidence": dict(sorted(conf_counts.items())),
        "pid_total": len(pids),
        "pid_units": sum(1 for p in pids if p.get("unit")),
        "pid_range_hints": sum(1 for p in pids if "range hint" in (p.get("source") or "")),
    }


def merge_trees(src_dirs: list[Path], out_dir: Path, *, package_id: str, name: str, version: str,
                make: str, region: str, priority: int, source_text: str) -> dict:
    """Merge single-family trees into one package. DTCs are keyed by display code (ADR-015 section 6)."""
    dtc_by_code: dict[str, dict] = {}
    conf_by_code: dict[str, str] = {}
    conflict_codes: set[str] = set()
    vehicle_by_key: dict[tuple, dict] = {}
    pid_by_id: dict[str, dict] = {}
    ecu_by_id: dict[str, dict] = {}
    family_reports = []
    conflicts: list[str] = []
    extended: dict[str, dict[str, dict]] = {name: {} for name in model.EXTENDED_JSON}

    for src in src_dirs:
        tree = load_tree(src)
        for name in model.EXTENDED_JSON:
            for rec in tree.get(name) or []:
                kept = extended[name].setdefault(rec.get("id"), rec)
                if kept is not rec and kept != rec:
                    conflicts.append(f"{name}: id '{rec.get('id')}' differs between source trees; the first is kept")
        report = tree["report"] or {}
        family_reports.append({"id": tree["manifest"].get("id"), "sources": report.get("sources", []),
                               "dtcs": len(tree["dtcs"]), "pids": len(tree["pids"])})
        family_conf = report.get("dtc_confidence", {})
        for rec in tree["dtcs"]:
            code = rec["display_code"]
            conf = family_conf.get(code, "none")
            if code not in dtc_by_code:
                dtc_by_code[code] = dict(rec)
                conf_by_code[code] = conf
                continue
            existing = dtc_by_code[code]
            if rec.get("description") and not existing.get("description"):
                existing["description"] = rec["description"]
                conf_by_code[code] = conf
            elif rec.get("description") and existing.get("description") and rec["description"] != existing["description"]:
                conflict_codes.add(code)
                line = f"{code}: '{existing['description']}' vs '{rec['description']}'"
                if line not in conflicts:  # the 1K/2K and 3K/4K families share one EN table
                    conflicts.append(line)
            if rec.get("source") and rec["source"] not in existing.get("source", ""):
                existing["source"] = f"{existing.get('source', '')} || {rec['source']}"
            if rec.get("system") and not existing.get("system"):
                existing["system"] = rec["system"]

        for pid in tree["pids"]:
            if pid["id"] not in pid_by_id:
                pid_by_id[pid["id"]] = dict(pid)
            else:
                pid_by_id[pid["id"]]["source"] += f" || also {pid['source']}"

        for veh in tree["vehicles"]:
            key = (veh.get("year"), veh.get("make"), veh.get("model"), veh.get("region"))
            vehicle_by_key.setdefault(key, veh)

        for ecu in tree["ecus"]:
            existing = ecu_by_id.get(ecu["id"])
            if existing is None:
                ecu_by_id[ecu["id"]] = dict(ecu, protocols=list(ecu.get("protocols", [])))
            else:
                for proto in ecu.get("protocols", []):
                    if proto not in existing["protocols"]:
                        existing["protocols"].append(proto)

    # Different wording from two families is not silently resolved: the description is left null.
    for code in conflict_codes:
        conf_by_code[code] = "conflicting"
        dtc_by_code[code]["description"] = None
    dtcs = [dtc_by_code[c] for c in sorted(dtc_by_code)]
    pids = [pid_by_id[k] for k in sorted(pid_by_id)]
    ecus = list(ecu_by_id.values())
    family_ids = ", ".join(str(f["id"]) for f in family_reports)
    for ecu in ecus:
        ecu["source"] = (f"NEXIQ protocol token(s) from merged families ({family_ids}); "
                         f"addressing {model.TODO_SPEC}")
    protocols = []
    for ecu in ecus:
        for proto in ecu["protocols"]:
            if proto not in protocols:
                protocols.append(proto)

    tier = compute_tier(pids, ecus)
    vehicles = list(vehicle_by_key.values())
    stats = _stats(dtcs, pids, conf_by_code, len(vehicles))
    manifest = build_manifest(
        package_id=package_id, name=name, version=version, tier=tier, make=make, region=region,
        priority=priority, protocols=protocols, source=source_text, coverage_note=coverage_note(stats, tier),
    )
    extended_lists = {name: [recs[k] for k in sorted(recs, key=str)] for name, recs in extended.items() if recs}
    apply_extended_manifest(manifest, extended_lists)
    report = {
        "kind": "merge",
        "package_id": package_id,
        "families": family_reports,
        "conflicts_left_null": conflicts,
        "stats": stats,
        "tier": tier,
    }
    write_tree(out_dir, manifest=manifest, ecus=ecus, dtcs=dtcs, pids=pids, services=[], vehicles=vehicles,
               extended=extended_lists,
               extras={
                   "import_report.json": json_bytes(report),
                   "COVERAGE.md": render_coverage(manifest, stats, family_reports, conflicts).encode("utf-8"),
               })
    return report


def render_coverage(manifest: dict, stats: dict, families: list[dict], conflicts: list[str]) -> str:
    lines = [
        f"# Coverage: {manifest['id']} {manifest['version']}",
        "",
        "Generated by `tools/oem-packager` from the NEXIQ eTechnician reference data (developer-side).",
        "Do not edit by hand; regenerate with `tools/oem-packager/scripts/make_allison.py`.",
        "",
        f"**Tier {manifest['tier']}** (quality badge). Tier is computed from the content, not asserted.",
        "",
        "| Tier | Requirement | Met? |",
        "|---|---|---|",
        f"| 0 | DTC descriptions | {'yes' if stats['dtc_described'] else 'no'} ({stats['dtc_described']} of {stats['dtc_total']} codes) |",
        f"| 1 | PID names **and units** | {'yes' if stats['pid_units'] else 'no'} ({stats['pid_units']} units; names present for {stats['pid_total']} PIDs) |",
        "| 2 | ECU addressing + live-data requests | no (addressing null, `TODO: needs spec from manual`) |",
        "| 3 | Procedures / actuator tests | no (none in NEXIQ data) |",
        "",
        "PIDs have names but no units, so the package stays at tier 0 and does not claim tier 1 (ADR-015 section 4).",
        "",
        "## Counts",
        "",
        f"- DTC display codes: **{stats['dtc_total']}**",
        f"- DTCs with a description: **{stats['dtc_described']}**",
        "  - corroborated (same text next to the code in 2+ places): "
        f"{stats['dtc_confidence'].get('corroborated', 0)}",
        "  - single adjacent text (one occurrence): "
        f"{stats['dtc_confidence'].get('single', 0)}",
        f"  - conflicting texts, left null: {stats['dtc_confidence'].get('conflicting', 0)}",
        f"  - no description text in the EN data: {stats['dtc_confidence'].get('none', 0)}",
        f"- PIDs (data points, `PID_`/`DP_` tokens): **{stats['pid_total']}**, units: {stats['pid_units']}, "
        f"BIN range hints: {stats['pid_range_hints']}",
        "- ECUs: 1 (TCM placeholder, addressing null)",
        "- Services: 0 (no UDS addressing or DIDs in the NEXIQ data; no state-changing services)",
        f"- Vehicles: {stats['vehicles']} **component-level transmission entries**, make Allison, models named from the",
        "  NEXIQ family names (Gen 3, Gen 4 1K/2K, Gen 4 3K/4K). These are transmission families, **not OEM vehicle",
        "  applications**. Year and engine are null (unknown, TODO: needs spec from manual). A selector can match them",
        "  by make and model only; it must not treat them as a verified vehicle fitment.",
        "- Procedures: 0",
        "",
        "## Families merged",
        "",
        "| Family id | Sources | DTC rows | PID rows |",
        "|---|---|---|---|",
    ]
    for fam in families:
        lines.append(f"| {fam['id']} | {', '.join(fam['sources'])} | {fam['dtcs']} | {fam['pids']} |")
    lines += [
        "",
        "Gen 4 BINs (`Allison_Gen_4_1K2K.BIN`, `Allison_Gen_4_3K4K.BIN`) carry no DTC code tokens. Their DTCs come",
        "from the shared `Allison_Gen_4.EN` table (a single code table, not split by variant). Gen 4 DTC rows are",
        "therefore attributed to the EN file, not to a variant BIN.",
        "",
        "## Provenance and confidence",
        "",
        "- Each DTC `source` names the NEXIQ file, whether the code came from the BIN code pool or only from EN text,",
        "  the description confidence, and the EN string index. Merged DTCs join their family sources with ` || `.",
        "- Description rule: text before a code (Gen 3 layout), or text between two copies of the same code (Gen 4",
        "  layout), within 2 strings. The scan stops at the next DTC token. Truncated labels (a strict prefix of a",
        "  longer string in the file) and UI labels (Status, DTC Group, Frame Number) are rejected. A code whose",
        "  adjacent texts disagree is left with a null description.",
        "- Gen 3 and Gen 4 can word the same code differently. Where both families give different non-null text, the",
        "  description is left null and both wordings are listed in the conflicts section below.",
        "- Single-occurrence descriptions are less certain than corroborated ones. Verify against the manual before",
        "  relying on them in a repair decision.",
        "- PID range hints are a numeric pair read as max then min. The order is inferred, not documented, and the",
        "  values are not scale factors.",
        "",
        "## Not in the data (stays null / TODO)",
        "",
        "- CAN addressing, J1939 addresses, UDS DIDs, request templates, PID units, scaling and offsets",
        "- DTC SPN/FMI, severity, numeric trouble codes",
        "- Procedures, actuator tests, safety warning texts",
        "- Model-year coverage for Allison-equipped vehicles",
        "",
    ]
    if conflicts:
        lines += ["## Conflicting descriptions (left null)", ""]
        lines += [f"- {c}" for c in conflicts]
        lines.append("")
    return "\n".join(lines)