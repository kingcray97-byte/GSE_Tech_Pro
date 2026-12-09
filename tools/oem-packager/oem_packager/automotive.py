"""Automotive (light-duty) data: normalise extraction trees and add the format-2 sections.

Three entry points, all developer-side and stdlib only:

* ``normalize_tree`` turns a source tree written by another tool (for example the CarOEM extraction
  pipelines) into one the tablet loader accepts. OEM transport tokens such as ``GMLAN_11`` or
  ``FORD_UDS_CAN`` are mapped to a ProtocolType and kept, unchanged, as ``topology.json`` networks.
  ``global`` regions become the three light-duty regions (never ``heavy_duty``). Ids the loader would
  refuse get a deterministic safe id, and the raw id stays in ``source``.
* ``import_extended`` reads the CSV staging layout in ``templates/extended/`` (topology, coding,
  bi-directional controls, resets) into a source tree.
* ``import_topology`` reads known extraction CSV shapes (Ford IDS ``ecus.csv``, a VW-style
  ``can_topology.csv``) into ``topology.json``.

Nothing here invents a value: a cell that is empty stays null, and every record keeps a ``confidence``
(source, derived, observed, unverified) so the UI can tell checked data from guesses (AGENTS.md rule 5).
Inputs are read in place; nothing from the input folders is copied except the JSON this module writes.
"""

from __future__ import annotations

import csv
import hashlib
import json
import re
import shutil
from pathlib import Path

from . import model, source
from .package import PackageError, check_source, json_bytes

LIST_SEP = "|"
LIGHT_DUTY_REGIONS = ("domestic", "asian", "european")


# ---------------------------------------------------------------------------------------------- helpers


def fix_id(raw: str) -> str:
    """A loader-safe id. Valid ids are kept exactly (case included); others get a cleaned stem plus a SHA-1 suffix."""
    if isinstance(raw, str) and model.ID_RE.match(raw) and not raw.endswith(".") \
            and raw.split(".", 1)[0].upper() not in model.RESERVED_DEVICE_NAMES:
        return raw
    text = str(raw)
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", text).strip("_.-")[:55] or "id"
    if cleaned.split(".", 1)[0].upper() in model.RESERVED_DEVICE_NAMES:
        cleaned = "x_" + cleaned
    return f"{cleaned}_{hashlib.sha1(text.encode('utf-8')).hexdigest()[:8]}"


def _read_json(path: Path, default):
    if not path.is_file():
        return default
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as exc:
        raise PackageError(f"{path}: invalid JSON ({exc})") from exc


def parse_int(text, *, field: str, where: str):
    """Decimal or 0x-hex integer; empty -> None."""
    if text is None:
        return None
    value = str(text).strip()
    if not value:
        return None
    try:
        return int(value, 16) if value.lower().startswith("0x") else int(value, 10)
    except ValueError as exc:
        raise PackageError(f"{where}: {field} '{value}' is not a decimal or 0x-hex integer") from exc


def parse_hex_id(text, *, field: str, where: str):
    """A CAN id written as hex with or without 0x (extraction CSVs write both); empty -> None."""
    value = (text or "").strip()
    if not value:
        return None
    try:
        return int(value[2:] if value.lower().startswith("0x") else value, 16)
    except ValueError as exc:
        raise PackageError(f"{where}: {field} '{value}' is not hex") from exc


def parse_bool(text, *, field: str, where: str):
    value = (text or "").strip().lower()
    if not value:
        return None
    if value in ("1", "true", "yes", "y"):
        return True
    if value in ("0", "false", "no", "n"):
        return False
    raise PackageError(f"{where}: {field} '{text}' is not true/false")


def parse_list(text) -> list[str]:
    return [part.strip() for part in (text or "").split(LIST_SEP) if part.strip()]


def parse_choices(text, *, where: str) -> list[dict]:
    """``0=Off|1=On`` -> enum values."""
    out = []
    for part in parse_list(text):
        value, sep, name = part.partition("=")
        if not sep or not name.strip():
            raise PackageError(f"{where}: choice '{part}' must be written value=name")
        out.append({"value": parse_int(value, field="choice value", where=where), "name": name.strip()})
    return out


def _cell(row: dict, key: str):
    value = row.get(key)
    if value is None:
        return None
    value = value.strip()
    return value or None


def read_csv(path: Path) -> list[dict]:
    """Rows of a UTF-8 CSV (BOM allowed). Lines whose first cell starts with ``#`` are comments."""
    with path.open(encoding="utf-8-sig", newline="") as handle:
        rows = []
        for row in csv.DictReader(handle):
            first = next(iter(row.values()), "") or ""
            if first.lstrip().startswith("#"):
                continue
            rows.append({(k or "").strip(): (v if isinstance(v, str) else "") for k, v in row.items()})
        return rows


def placeholder_ecu(ecu_id: str, name: str | None, origin: str) -> dict:
    """An ECU added so a section can reference it. Addressing stays null unless the section gives it."""
    return {
        "id": ecu_id,
        "name": name,
        "description": None,
        "request_id": None,
        "response_id": None,
        "is_extended": False,
        "target_address": None,
        "source_address": None,
        "protocols": [],
        "source": f"added by oem-packager from {origin}; addressing is in topology.json",
    }


def _upsert(existing: list[dict], new: list[dict]) -> tuple[list[dict], int, int]:
    by_id = {r.get("id"): r for r in existing}
    added = replaced = 0
    for rec in new:
        if rec["id"] in by_id:
            replaced += 1
        else:
            added += 1
        by_id[rec["id"]] = rec
    return [by_id[k] for k in sorted(by_id, key=str)], added, replaced


def _write_sections(tree: Path, sections: dict[str, list], *, add_ecus: list[dict]) -> dict:
    """Upsert section records into ``tree`` and set format 2 / capabilities in its manifest."""
    manifest_path = tree / model.MANIFEST_NAME
    if not manifest_path.is_file():
        raise PackageError(f"'{tree}' is not a source tree (no {model.MANIFEST_NAME})")
    manifest = _read_json(manifest_path, {})
    summary: dict[str, dict] = {}
    if add_ecus:
        ecus = _read_json(tree / "ecus.json", [])
        known = {e.get("id") for e in ecus}
        fresh = [e for e in add_ecus if e["id"] not in known]
        (tree / "ecus.json").write_bytes(json_bytes(ecus + fresh))
        summary["ecus.json"] = {"added": len(fresh), "replaced": 0}
    merged: dict[str, list] = {}
    for name in model.EXTENDED_JSON:
        current = _read_json(tree / name, [])
        if name in sections and sections[name]:
            current, added, replaced = _upsert(current, sections[name])
            summary[name] = {"added": added, "replaced": replaced}
            (tree / name).write_bytes(json_bytes(current))
        merged[name] = current
    source.apply_extended_manifest(manifest, merged)
    manifest["files"] = []
    manifest_path.write_bytes(json_bytes(manifest))
    return summary


def _check(tree: Path) -> tuple[list[str], list[str]]:
    _manifest, _content, errors, warnings = check_source(tree)
    return errors, warnings


# -------------------------------------------------------------------------------------------- normalize


def _map_protocol(token, protocol_map: dict[str, str]):
    if not isinstance(token, str):
        return None
    key = token.strip().lower()
    if key in protocol_map:
        return protocol_map[key]
    return model.PROTOCOL_ALIASES.get(key)


def normalize_tree(src: Path, out: Path, *, regions: list[str] | None = None,
                   protocol_map: dict[str, str] | None = None, package_id: str | None = None,
                   version: str | None = None, transport_topology: bool = True,
                   makes: list[str] | None = None, priority: int | None = None) -> dict:
    """Write a loader-valid copy of the source tree ``src`` to ``out`` and return a report.

    ``regions`` replaces the manifest regions (and every vehicle entry's region when exactly one is given).
    ``protocol_map`` adds ``TOKEN -> protocol`` mappings on top of :data:`model.PROTOCOL_ALIASES`.
    ``makes`` replaces ``match.makes`` (the app compares the vehicle's make exactly, so a group name such as
    ``GM`` or a tool name never matches a vehicle). ``priority`` replaces the manifest priority.
    Raises :class:`PackageError` when a token or region cannot be mapped; nothing is written then.
    """
    if src.resolve() == out.resolve():
        raise PackageError("--out must be a different folder from --src (the input is read in place)")
    if not (src / model.MANIFEST_NAME).is_file():
        raise PackageError(f"'{src}' has no {model.MANIFEST_NAME}")
    pmap = {k.strip().lower(): v for k, v in (protocol_map or {}).items()}
    for value in pmap.values():
        if value not in model.PROTOCOLS:
            raise PackageError(f"--protocol-map target '{value}' is not one of {', '.join(model.PROTOCOLS)}")
    for region in regions or []:
        if region not in model.REGIONS:
            raise PackageError(f"--region '{region}' is not one of {', '.join(model.REGIONS)}")

    manifest = _read_json(src / model.MANIFEST_NAME, {})
    ecus = _read_json(src / "ecus.json", [])
    dtcs = _read_json(src / "dtcs.json", [])
    pids = _read_json(src / "pids.json", [])
    services = _read_json(src / "services.json", [])
    vehicles = _read_json(src / "vehicles.json", [])
    sections = {name: _read_json(src / name, []) for name in model.EXTENDED_JSON}
    changes: list[str] = []
    unmapped: dict[str, str] = {}

    # Regions --------------------------------------------------------------------------------------
    match = dict(manifest.get("match") or {})
    if regions:
        if match.get("regions") != list(regions):
            changes.append(f"match.regions {match.get('regions')} -> {list(regions)} (--region)")
        match["regions"] = list(regions)
    else:
        mapped: list[str] = []
        for region in match.get("regions", []) or []:
            if region in model.REGIONS:
                targets = (region,)
            elif region in model.REGION_ALIASES:
                targets = model.REGION_ALIASES[region]
                changes.append(f"match.regions '{region}' -> {list(targets)} (light-duty only, never heavy_duty)")
            else:
                unmapped[f"region '{region}'"] = "pass --region"
                continue
            mapped += [t for t in targets if t not in mapped]
        match["regions"] = mapped
    for index, veh in enumerate(vehicles):
        if regions and len(regions) == 1 and veh.get("region") != regions[0]:
            changes.append(f"vehicles[{index}].region '{veh.get('region')}' -> '{regions[0]}' (--region)")
            veh["region"] = regions[0]
        elif veh.get("region") not in model.REGIONS:
            unmapped[f"vehicles[{index}].region '{veh.get('region')}'"] = "pass exactly one --region"

    if makes is not None:
        cleaned = [m.strip() for m in makes if m and m.strip()]
        if not cleaned:
            raise PackageError("--make needs a non-empty make name")
        if match.get("makes") != cleaned:
            changes.append(f"match.makes {match.get('makes')} -> {cleaned} (--make)")
        match["makes"] = cleaned

    # Protocols ------------------------------------------------------------------------------------
    transports: dict[str, list[str]] = {}  # raw token -> ECU ids that carried it

    def map_list(tokens, where, ecu_id=None):
        out_list = []
        for token in tokens or []:
            proto = _map_protocol(token, pmap)
            if proto is None:
                unmapped[f"protocol '{token}'"] = f"seen in {where}; pass --protocol-map {token}=<{'|'.join(model.PROTOCOLS)}>"
                continue
            if token != proto:
                if ecu_id is not None and token.strip().lower() not in model.PROTOCOLS:
                    transports.setdefault(token, []).append(ecu_id)
            if proto not in out_list:
                out_list.append(proto)
        return out_list

    raw_match_protocols = list(match.get("protocols", []) or [])
    match["protocols"] = map_list(raw_match_protocols, "manifest match")
    if match["protocols"] != raw_match_protocols:
        changes.append(f"match.protocols {raw_match_protocols} -> {match['protocols']}")
    for dtc in dtcs:
        raw = dtc.get("protocol")
        if raw is not None and raw not in model.PROTOCOLS:
            mapped_list = map_list([raw], "dtcs.json")
            dtc["protocol"] = mapped_list[0] if mapped_list else None

    # Ids ------------------------------------------------------------------------------------------
    ecu_map: dict[str, str] = {}
    for ecu in ecus:
        raw_id = ecu.get("id")
        new_id = fix_id(raw_id)
        if new_id != raw_id:
            ecu_map[raw_id] = new_id
            ecu["id"] = new_id
            ecu["source"] = _append(ecu.get("source"), f"raw id '{raw_id}'")
        raw_protocols = list(ecu.get("protocols", []) or [])
        ecu["protocols"] = map_list(raw_protocols, f"ecus.json '{new_id}'", new_id)
        if ecu["protocols"] != raw_protocols:
            ecu["source"] = _append(ecu.get("source"), f"source protocol token(s) {raw_protocols}")
    for label, records in (("pids.json", pids), ("services.json", services)):
        for rec in records:
            raw_id = rec.get("id")
            new_id = fix_id(raw_id)
            if new_id != raw_id:
                rec["id"] = new_id
                rec["source"] = _append(rec.get("source"), f"raw id '{raw_id}'")
                changes.append(f"{label}: id '{raw_id}' -> '{new_id}'")
    for raw_id, new_id in ecu_map.items():
        changes.append(f"ecus.json: id '{raw_id}' -> '{new_id}'")

    def remap(value):
        return ecu_map.get(value, value)

    for veh in vehicles:
        veh["ecu_ids"] = [remap(e) for e in veh.get("ecu_ids", []) or []]
    match["ecu_ids"] = [remap(e) for e in match.get("ecu_ids", []) or []]
    for net in sections["topology.json"]:
        if net.get("gateway_ecu_id") is not None:
            net["gateway_ecu_id"] = remap(net["gateway_ecu_id"])
        for node in net.get("nodes", []) or []:
            node["ecu_id"] = remap(node.get("ecu_id"))
    for name in ("coding.json", "actuators.json", "resets.json"):
        for rec in sections[name]:
            if rec.get("ecu_id") is not None:
                rec["ecu_id"] = remap(rec["ecu_id"])

    if unmapped:
        lines = [f"{what}: {hint}" for what, hint in sorted(unmapped.items())]
        raise PackageError("cannot normalise; nothing was written:\n  " + "\n  ".join(lines))

    # Raw transports -> topology networks (kept exactly as the source spells them) -------------------
    if transport_topology and transports:
        by_ecu = {e["id"]: e for e in ecus}
        existing = {n.get("id") for n in sections["topology.json"]}
        for token in sorted(transports):
            net_id = fix_id("transport." + token.lower())
            if net_id in existing:
                continue
            nodes = []
            for ecu_id in dict.fromkeys(transports[token]):
                ecu = by_ecu[ecu_id]
                nodes.append({"ecu_id": ecu_id, "request_id": ecu.get("request_id"),
                              "response_id": ecu.get("response_id"), "diag_address": None,
                              "confidence": None, "source": None})
            ids = [n["request_id"] for n in nodes if n["request_id"] is not None]
            sections["topology.json"].append({
                "id": net_id,
                "name": f"{token} (source transport)",
                "kind": None,
                "transport": token,
                "bitrate": None,
                "is_extended": bool(ids) and all(i > 0x7FF for i in ids),
                "functional_request_id": None,
                "gateway_ecu_id": None,
                "platforms": [],
                "nodes": nodes,
                "confidence": "unverified",
                "source": (f"oem-packager normalize: ECUs whose source protocol token was '{token}'. Physical bus "
                           "kind and bit rate are not in the source (null)."),
            })
            changes.append(f"topology.json: network '{net_id}' for transport '{token}' ({len(nodes)} ECUs)")

    # Manifest -------------------------------------------------------------------------------------
    known_keys = ("format_version", "id", "name", "version", "engine_api_min", "engine_api_max", "tier", "match",
                  "priority", "capabilities", "files", "source", "coverage_note")
    dropped = [k for k in manifest if k not in known_keys]
    if dropped:
        changes.append(f"manifest: dropped unknown keys {dropped}")
    manifest = {k: manifest.get(k) for k in known_keys if k in manifest}
    manifest["match"] = match
    manifest["files"] = []
    manifest["format_version"] = model.SCHEMA_FORMAT_VERSION
    manifest.setdefault("engine_api_min", model.ENGINE_API_MIN)
    manifest.setdefault("engine_api_max", model.ENGINE_API_MAX)
    manifest.setdefault("priority", 10)
    if priority is not None:
        manifest["priority"] = priority
    if package_id:
        manifest["id"] = package_id
    if version:
        manifest["version"] = version
    unknown_caps = [c for c in manifest.get("capabilities", []) or [] if c not in model.KNOWN_CAPABILITIES]
    if unknown_caps:
        manifest["capabilities"] = [c for c in manifest["capabilities"] if c not in unknown_caps]
        changes.append(f"manifest: dropped unknown capabilities {unknown_caps}")
    computed = _content_tier(pids, ecus, services, src)
    if not isinstance(manifest.get("tier"), int) or manifest["tier"] > computed:
        changes.append(f"manifest: tier {manifest.get('tier')} -> {computed} (computed from content)")
        manifest["tier"] = computed
    source.apply_extended_manifest(manifest, sections)

    # Write ----------------------------------------------------------------------------------------
    if out.exists():
        shutil.rmtree(out)
    source.write_tree(out, manifest=manifest, ecus=ecus, dtcs=dtcs, pids=pids, services=services,
                      vehicles=vehicles, extended=sections)
    for sub in ("procedures", "strings"):
        if (src / sub).is_dir():
            shutil.copytree(src / sub, out / sub)
    if (src / "COVERAGE.md").is_file():
        shutil.copy2(src / "COVERAGE.md", out / "COVERAGE.md")
    errors, warnings = _check(out)
    report = {
        "kind": "normalize",
        "source_tree": str(src),
        "package_id": manifest.get("id"),
        "format_version": manifest["format_version"],
        "changes": changes,
        "transports": {k: len(v) for k, v in sorted(transports.items())},
        "errors": errors,
        "warnings": warnings,
    }
    (out / "import_report.json").write_bytes(json_bytes(report))
    return report


def _append(text, extra: str) -> str:
    return f"{text}; {extra}" if text else extra


def _content_tier(pids: list, ecus: list, services: list, src: Path) -> int:
    tier = source.compute_tier(pids, ecus)
    has_procedures = (src / "procedures").is_dir() and any((src / "procedures").glob("*.json"))
    if tier == 2 and (services or has_procedures):
        return 3
    return tier


# ------------------------------------------------------------------------------------- import-extended

STAGING_FILES = ("networks.csv", "network_nodes.csv", "coding.csv", "coding_fields.csv", "actuators.csv",
                 "actuator_parameters.csv", "resets.csv")


def _confidence(row, where, default="unverified"):
    value = _cell(row, "confidence") or default
    if value not in model.CONFIDENCE_VALUES:
        raise PackageError(f"{where}: confidence '{value}' must be one of {', '.join(model.CONFIDENCE_VALUES)}")
    return value


def _require(row, key, where):
    value = _cell(row, key)
    if value is None:
        raise PackageError(f"{where}: '{key}' is required")
    return value


def read_staging(staging: Path) -> tuple[dict[str, list], list[dict]]:
    """Parse the CSV staging folder. Returns (sections, ECUs to add when missing)."""
    if not staging.is_dir():
        raise PackageError(f"staging folder '{staging}' does not exist")
    present = [n for n in STAGING_FILES if (staging / n).is_file()]
    if not present:
        raise PackageError(f"'{staging}' has none of {', '.join(STAGING_FILES)}")
    sections: dict[str, list] = {}
    ecu_names: dict[str, str | None] = {}

    def note_ecu(ecu_id, name=None):
        if ecu_id is not None and (ecu_id not in ecu_names or (name and not ecu_names[ecu_id])):
            ecu_names[ecu_id] = name

    # Topology
    nets: dict[str, dict] = {}
    if (staging / "networks.csv").is_file():
        for i, row in enumerate(read_csv(staging / "networks.csv"), 2):
            where = f"networks.csv line {i}"
            net_id = _require(row, "network_id", where)
            kind = _cell(row, "kind")
            if kind is not None and kind not in model.NETWORK_KINDS:
                raise PackageError(f"{where}: kind '{kind}' must be one of {', '.join(model.NETWORK_KINDS)}")
            nets[net_id] = {
                "id": net_id,
                "name": _cell(row, "name"),
                "kind": kind,
                "transport": _cell(row, "transport"),
                "bitrate": parse_int(_cell(row, "bitrate"), field="bitrate", where=where),
                "is_extended": bool(parse_bool(_cell(row, "is_extended"), field="is_extended", where=where)),
                "functional_request_id": parse_int(_cell(row, "functional_request_id"),
                                                   field="functional_request_id", where=where),
                "gateway_ecu_id": _cell(row, "gateway_ecu_id"),
                "platforms": parse_list(_cell(row, "platforms")),
                "nodes": [],
                "confidence": _confidence(row, where),
                "source": _cell(row, "source"),
            }
            note_ecu(nets[net_id]["gateway_ecu_id"])
    if (staging / "network_nodes.csv").is_file():
        for i, row in enumerate(read_csv(staging / "network_nodes.csv"), 2):
            where = f"network_nodes.csv line {i}"
            net_id = _require(row, "network_id", where)
            if net_id not in nets:
                raise PackageError(f"{where}: network '{net_id}' is not in networks.csv")
            ecu_id = _require(row, "ecu_id", where)
            note_ecu(ecu_id, _cell(row, "ecu_name"))
            conf = _cell(row, "confidence")
            if conf is not None and conf not in model.CONFIDENCE_VALUES:
                raise PackageError(f"{where}: confidence '{conf}' is not allowed")
            nets[net_id]["nodes"].append({
                "ecu_id": ecu_id,
                "request_id": parse_int(_cell(row, "request_id"), field="request_id", where=where),
                "response_id": parse_int(_cell(row, "response_id"), field="response_id", where=where),
                "diag_address": parse_int(_cell(row, "diag_address"), field="diag_address", where=where),
                "confidence": conf,
                "source": _cell(row, "source"),
            })
    if nets:
        sections["topology.json"] = list(nets.values())

    # Coding
    codings: dict[str, dict] = {}
    if (staging / "coding.csv").is_file():
        for i, row in enumerate(read_csv(staging / "coding.csv"), 2):
            where = f"coding.csv line {i}"
            cid = _require(row, "coding_id", where)
            ecu_id = _require(row, "ecu_id", where)
            note_ecu(ecu_id)
            codings[cid] = {
                "id": cid,
                "ecu_id": ecu_id,
                "name": _require(row, "name", where),
                "description": _cell(row, "description"),
                "kind": _cell(row, "kind") or "long_coding",
                "did": parse_int(_cell(row, "did"), field="did", where=where),
                "adaptation_channel": parse_int(_cell(row, "adaptation_channel"), field="adaptation_channel", where=where),
                "length_bytes": parse_int(_cell(row, "length_bytes"), field="length_bytes", where=where),
                "session": parse_int(_cell(row, "session"), field="session", where=where),
                "requires_security_access": parse_bool(_cell(row, "requires_security_access"),
                                                       field="requires_security_access", where=where),
                "fields": [],
                "platforms": parse_list(_cell(row, "platforms")),
                "required_capability": _cell(row, "required_capability") or "ecu_coding",
                "safety_warning_refs": parse_list(_cell(row, "safety_warning_refs")),
                "confidence": _confidence(row, where),
                "source": _cell(row, "source"),
            }
    if (staging / "coding_fields.csv").is_file():
        for i, row in enumerate(read_csv(staging / "coding_fields.csv"), 2):
            where = f"coding_fields.csv line {i}"
            cid = _require(row, "coding_id", where)
            if cid not in codings:
                raise PackageError(f"{where}: coding '{cid}' is not in coding.csv")
            codings[cid]["fields"].append({
                "name": _require(row, "name", where),
                "description": _cell(row, "description"),
                "byte_index": parse_int(_require(row, "byte_index", where), field="byte_index", where=where),
                "bit_offset": parse_int(_cell(row, "bit_offset") or "0", field="bit_offset", where=where),
                "bit_length": parse_int(_cell(row, "bit_length") or "1", field="bit_length", where=where),
                "choices": parse_choices(_cell(row, "choices"), where=where),
            })
    if codings:
        sections["coding.json"] = list(codings.values())

    # Bi-directional controls
    actuators: dict[str, dict] = {}
    if (staging / "actuators.csv").is_file():
        for i, row in enumerate(read_csv(staging / "actuators.csv"), 2):
            where = f"actuators.csv line {i}"
            aid = _require(row, "actuator_id", where)
            ecu_id = _require(row, "ecu_id", where)
            note_ecu(ecu_id)
            actuators[aid] = {
                "id": aid,
                "ecu_id": ecu_id,
                "name": _require(row, "name", where),
                "description": _cell(row, "description"),
                "method": _cell(row, "method") or "io_control",
                "did": parse_int(_cell(row, "did"), field="did", where=where),
                "routine_id": parse_int(_cell(row, "routine_id"), field="routine_id", where=where),
                "control_options": parse_list(_cell(row, "control_options")),
                "parameters": [],
                "max_duration_seconds": parse_int(_cell(row, "max_duration_seconds"),
                                                  field="max_duration_seconds", where=where),
                "preconditions": parse_list(_cell(row, "preconditions")),
                "session": parse_int(_cell(row, "session"), field="session", where=where),
                "requires_security_access": parse_bool(_cell(row, "requires_security_access"),
                                                       field="requires_security_access", where=where),
                "required_capability": _cell(row, "required_capability") or "actuator_test",
                "safety_warning_refs": parse_list(_cell(row, "safety_warning_refs")),
                "confidence": _confidence(row, where),
                "source": _cell(row, "source"),
            }
    if (staging / "actuator_parameters.csv").is_file():
        for i, row in enumerate(read_csv(staging / "actuator_parameters.csv"), 2):
            where = f"actuator_parameters.csv line {i}"
            aid = _require(row, "actuator_id", where)
            if aid not in actuators:
                raise PackageError(f"{where}: actuator '{aid}' is not in actuators.csv")
            actuators[aid]["parameters"].append({
                "name": _require(row, "name", where),
                "description": _cell(row, "description"),
                "type": _cell(row, "type") or "byte",
                "default": _cell(row, "default"),
                "choices": parse_choices(_cell(row, "choices"), where=where),
            })
    if actuators:
        sections["actuators.json"] = list(actuators.values())

    # Resets
    if (staging / "resets.csv").is_file():
        resets = []
        for i, row in enumerate(read_csv(staging / "resets.csv"), 2):
            where = f"resets.csv line {i}"
            ecu_id = _cell(row, "ecu_id")
            note_ecu(ecu_id)
            resets.append({
                "id": _require(row, "reset_id", where),
                "ecu_id": ecu_id,
                "name": _require(row, "name", where),
                "description": _cell(row, "description"),
                "purpose": _cell(row, "purpose") or "other",
                "method": _cell(row, "method") or "procedure",
                "reset_type": parse_int(_cell(row, "reset_type"), field="reset_type", where=where),
                "routine_id": parse_int(_cell(row, "routine_id"), field="routine_id", where=where),
                "did": parse_int(_cell(row, "did"), field="did", where=where),
                "data_hex": _cell(row, "data_hex"),
                "procedure_id": _cell(row, "procedure_id"),
                "preconditions": parse_list(_cell(row, "preconditions")),
                "session": parse_int(_cell(row, "session"), field="session", where=where),
                "requires_security_access": parse_bool(_cell(row, "requires_security_access"),
                                                       field="requires_security_access", where=where),
                "platforms": parse_list(_cell(row, "platforms")),
                "required_capability": _cell(row, "required_capability") or "reset_services",
                "safety_warning_refs": parse_list(_cell(row, "safety_warning_refs")),
                "confidence": _confidence(row, where),
                "source": _cell(row, "source"),
            })
        if resets:
            sections["resets.json"] = resets

    add = [placeholder_ecu(eid, name, f"staging '{staging.name}'") for eid, name in sorted(ecu_names.items())]
    return sections, add


def import_extended(staging: Path, into: Path, *, add_missing_ecus: bool = False) -> dict:
    """Upsert the staging CSVs into the source tree ``into`` (records with the same id are replaced)."""
    sections, ecus = read_staging(staging)
    summary = _write_sections(into, sections, add_ecus=ecus if add_missing_ecus else [])
    errors, warnings = _check(into)
    return {"kind": "import-extended", "staging": str(staging), "into": str(into), "summary": summary,
            "errors": errors, "warnings": warnings}


# ------------------------------------------------------------------------------------- import-topology

TOPOLOGY_FORMATS = ("ford-ids-ecus", "vw-can-topology")
_DEFAULT_CONFIDENCE = {
    # Ford IDS ECUs/*.xml records give the CAN ids directly.
    "ford-ids-ecus": "source",
    # The VW-style table writes request = 0x700 + address, response = 0x708 + address; whether that is read or
    # computed is not recorded in the file, so it is unverified until someone checks it.
    "vw-can-topology": "unverified",
}


def _bitrate(text, where):
    value = (text or "").strip().upper()
    if not value:
        return None
    m = re.fullmatch(r"(\d+(?:\.\d+)?)\s*([KM]?)(?:BPS|BIT/S)?", value)
    if not m:
        raise PackageError(f"{where}: baud '{text}' is not a bit rate like 500K")
    factor = {"": 1, "K": 1000, "M": 1_000_000}[m.group(2)]
    return int(float(m.group(1)) * factor)


def read_topology(fmt: str, path: Path, *, confidence: str | None = None,
                  platforms: list[str] | None = None) -> tuple[list[dict], list[dict]]:
    """Networks and the ECUs they reference, from a known extraction CSV."""
    if fmt not in TOPOLOGY_FORMATS:
        raise PackageError(f"--format must be one of {', '.join(TOPOLOGY_FORMATS)}")
    conf = confidence or _DEFAULT_CONFIDENCE[fmt]
    if conf not in model.CONFIDENCE_VALUES:
        raise PackageError(f"--confidence must be one of {', '.join(model.CONFIDENCE_VALUES)}")
    wanted = set(platforms or [])
    rows = read_csv(path)
    nets: dict[str, dict] = {}
    ecus: dict[str, dict] = {}
    label = path.name

    if fmt == "ford-ids-ecus":
        required = {"platform", "id", "moduletype", "baud", "can_request", "can_response"}
        _need_columns(rows, required, label)
        for i, row in enumerate(rows, 2):
            where = f"{label} line {i}"
            platform = _cell(row, "platform") or ""
            if wanted and platform not in wanted:
                continue
            baud = _cell(row, "baud")
            net_id = fix_id(f"{platform}.{baud or 'unknown'}")
            net = nets.setdefault(net_id, {
                "id": net_id, "name": f"{platform} CAN {baud or '(bit rate unknown)'}", "kind": "can",
                "transport": None, "bitrate": _bitrate(baud, where), "is_extended": False,
                "functional_request_id": None, "gateway_ecu_id": None, "platforms": [platform] if platform else [],
                "nodes": [], "confidence": conf,
                "source": f"Ford IDS ECU records ({label}), platform {platform}, baud {baud}",
            })
            raw = f"{platform}.{_cell(row, 'id')}"
            ecu_id = fix_id(raw)
            req = parse_hex_id(_cell(row, "can_request"), field="can_request", where=where)
            rsp = parse_hex_id(_cell(row, "can_response"), field="can_response", where=where)
            ecus.setdefault(ecu_id, placeholder_ecu(ecu_id, _cell(row, "moduletype"), f"{label} ({raw})"))
            if any(n["ecu_id"] == ecu_id for n in net["nodes"]):
                continue
            net["nodes"].append({"ecu_id": ecu_id, "request_id": req, "response_id": rsp, "diag_address": None,
                                 "confidence": None,
                                 "source": f"{raw}; addressing {_cell(row, 'addressing') or 'unknown'}"})
            if req is not None and req > 0x7FF:
                net["is_extended"] = True
    else:  # vw-can-topology
        required = {"Topology", "ModuleAddressHex", "PhysReq", "PhysResp"}
        _need_columns(rows, required, label)
        for i, row in enumerate(rows, 2):
            where = f"{label} line {i}"
            topo = _cell(row, "Topology") or ""
            if wanted and topo not in wanted:
                continue
            net_id = fix_id(topo)
            net = nets.setdefault(net_id, {
                "id": net_id, "name": topo, "kind": "can", "transport": None, "bitrate": None,
                "is_extended": False, "functional_request_id": None, "gateway_ecu_id": None,
                "platforms": [topo] if topo else [], "nodes": [], "confidence": conf,
                "source": f"{label}: vehicle topology '{topo}'",
            })
            address = parse_hex_id(_cell(row, "ModuleAddressHex"), field="ModuleAddressHex", where=where)
            if address is None:
                raise PackageError(f"{where}: ModuleAddressHex is required")
            ecu_id = f"addr_{address:02X}"
            ecus.setdefault(ecu_id, placeholder_ecu(ecu_id, None, f"{label} (module address 0x{address:02X})"))
            if any(n["ecu_id"] == ecu_id for n in net["nodes"]):
                continue
            req = parse_hex_id(_cell(row, "PhysReq"), field="PhysReq", where=where)
            net["nodes"].append({
                "ecu_id": ecu_id,
                "request_id": req,
                "response_id": parse_hex_id(_cell(row, "PhysResp"), field="PhysResp", where=where),
                "diag_address": address,
                "confidence": None,
                "source": None,
            })
            if req is not None and req > 0x7FF:
                net["is_extended"] = True
    if not nets:
        raise PackageError(f"{label}: no rows matched" + (f" platform(s) {sorted(wanted)}" if wanted else ""))
    return [nets[k] for k in sorted(nets)], [ecus[k] for k in sorted(ecus)]


def _need_columns(rows, required, label):
    if not rows:
        raise PackageError(f"{label}: no data rows")
    missing = required - set(rows[0])
    if missing:
        raise PackageError(f"{label}: missing column(s) {', '.join(sorted(missing))}")


def import_topology(fmt: str, path: Path, into: Path, *, add_missing_ecus: bool = False,
                    confidence: str | None = None, platforms: list[str] | None = None) -> dict:
    networks, ecus = read_topology(fmt, path, confidence=confidence, platforms=platforms)
    summary = _write_sections(into, {"topology.json": networks}, add_ecus=ecus if add_missing_ecus else [])
    errors, warnings = _check(into)
    return {"kind": "import-topology", "format": fmt, "input": str(path), "into": str(into),
            "networks": len(networks), "nodes": sum(len(n["nodes"]) for n in networks),
            "summary": summary, "errors": errors, "warnings": warnings}


# ------------------------------------------------------------------------------------------------ combine


def _join_source(a, b):
    if not b or (a and b in a):
        return a
    return f"{a} || {b}" if a else b


def combine_trees(srcs: list[Path], out: Path, *, package_id: str, name: str, version: str,
                  makes: list[str] | None = None, priority: int | None = None,
                  text_conflicts: str = "null") -> dict:
    """Merge loader-valid source trees of one make into one tree (for example Ford ODX + Ford IDS).

    DTCs are keyed by display code (case-insensitive). The first non-empty description is kept; two different
    descriptions, or two different numeric codes, are left null and listed in ``import_report.json`` (the
    packager never picks one wording over another). ECUs, services and format-2 records are keyed by id: the
    first is kept and a differing duplicate is reported. A PID id reused with a different name gets a
    source-scoped id. Nothing is written when an input is missing or not valid.

    ``text_conflicts="note"`` is for a caller that has decided which source's wording leads: the first input's
    description is kept and each differing wording is appended as "(<package id> wording: ...)", so no text is
    lost. The default, ``"null"``, leaves the description null.
    """
    if text_conflicts not in ("null", "note"):
        raise PackageError("text_conflicts must be 'null' or 'note'")
    if len(srcs) < 2:
        raise PackageError("combine needs at least two --src trees")
    if any(src.resolve() == out.resolve() for src in srcs):
        raise PackageError("--out must differ from every --src (inputs are read in place)")
    trees = []
    for src in srcs:
        _manifest, _content, errors, _warnings = check_source(src)
        if errors:
            raise PackageError(f"'{src}' is not a valid source tree (run normalize first):\n  " + "\n  ".join(errors[:10]))
        tree = source.load_tree(src)
        tree["path"] = src
        trees.append(tree)

    conflicts: list[str] = []
    dtc_by: dict[str, dict] = {}
    text_conflict: set[str] = set()
    noted: set[str] = set()
    wordings: dict[str, set[str]] = {}
    numeric_conflict: set[str] = set()
    ecu_by: dict[str, dict] = {}
    pid_by: dict[str, dict] = {}
    svc_by: dict[str, dict] = {}
    vehicles: list[dict] = []
    sections: dict[str, dict] = {n: {} for n in model.EXTENDED_JSON}
    procedures: dict[str, bytes] = {}
    m_makes: list[str] = []
    m_regions: list[str] = []
    m_protocols: list[str] = []
    any_region = any_protocol = False  # an empty match list means "any"; one such input keeps the result open
    caps: list[str] = []
    sources: list[str] = []
    year_min = year_max = None
    year_set = False

    def add_unique(target, values):
        for v in values or []:
            if v not in target:
                target.append(v)

    for tree in trees:
        man = tree["manifest"]
        label = man.get("id")
        match = man.get("match") or {}
        add_unique(m_makes, match.get("makes"))
        add_unique(m_regions, match.get("regions"))
        add_unique(m_protocols, match.get("protocols"))
        any_region = any_region or not match.get("regions")
        any_protocol = any_protocol or not match.get("protocols")
        add_unique(caps, man.get("capabilities"))
        if man.get("source"):
            sources.append(f"{label}: {man['source']}")
        # Year bounds: the union of ranges; an open bound on any input keeps it open.
        lo, hi = match.get("year_min"), match.get("year_max")
        if not year_set:
            year_min, year_max, year_set = lo, hi, True
        else:
            year_min = None if lo is None or year_min is None else min(year_min, lo)
            year_max = None if hi is None or year_max is None else max(year_max, hi)

        for dtc in tree["dtcs"]:
            key = dtc["display_code"].upper()
            kept = dtc_by.get(key)
            if kept is None:
                dtc_by[key] = dict(dtc)
                continue
            new_text, old_text = dtc.get("description"), kept.get("description")
            if text_conflicts == "note" and new_text and old_text:
                # Compare with the lead wording and the wordings already noted, not the noted text itself.
                seen = wordings.setdefault(key, {old_text.strip().casefold()})
                if new_text.strip().casefold() not in seen:
                    seen.add(new_text.strip().casefold())
                    kept["description"] = f"{old_text.strip()} ({label} wording: {new_text.strip()})"
                    noted.add(key)
                    conflicts.append(f"dtcs.json {kept['display_code']}: {label} wording kept as a note")
            elif new_text and old_text and new_text.strip() != old_text.strip():
                text_conflict.add(key)
                conflicts.append(f"dtcs.json {kept['display_code']}: '{old_text}' vs '{new_text}' ({label}); left null")
            elif new_text and not old_text and key not in text_conflict:
                kept["description"] = new_text
            new_num, old_num = dtc.get("numeric_code"), kept.get("numeric_code")
            if new_num is not None and old_num is not None and new_num != old_num:
                numeric_conflict.add(key)
            elif new_num is not None and old_num is None and key not in numeric_conflict:
                kept["numeric_code"] = new_num
            for field in ("system", "severity", "spn", "fmi", "protocol"):
                if kept.get(field) is None and dtc.get(field) is not None:
                    kept[field] = dtc[field]
            kept["source"] = _join_source(kept.get("source"), dtc.get("source"))

        for ecu in tree["ecus"]:
            kept = ecu_by.setdefault(ecu["id"], ecu)
            if kept is not ecu and kept != ecu:
                conflicts.append(f"ecus.json '{ecu['id']}' differs in {label}; the first is kept")
        for pid in tree["pids"]:
            kept = pid_by.get(pid["id"])
            if kept is None:
                pid_by[pid["id"]] = dict(pid)
            elif kept.get("name") == pid.get("name"):
                kept["source"] = _join_source(kept.get("source"), pid.get("source"))
            else:
                new_id = fix_id(f"{pid['id'][:40]}_{label}")
                if new_id in pid_by:
                    new_id = fix_id(f"{pid['id']} {label} {pid.get('name')}")
                pid_by[new_id] = dict(pid, id=new_id, source=_join_source(pid.get("source"), f"raw id '{pid['id']}' in {label}"))
                conflicts.append(f"pids.json '{pid['id']}' has another name in {label}; kept as '{new_id}'")
        for svc in tree["services"]:
            kept = svc_by.setdefault(svc["id"], svc)
            if kept is not svc and kept != svc:
                conflicts.append(f"services.json '{svc['id']}' differs in {label}; the first is kept")
        for veh in tree["vehicles"]:
            if veh not in vehicles:
                vehicles.append(veh)
        for section in model.EXTENDED_JSON:  # not `name`: that is the package name argument
            for rec in tree.get(section) or []:
                kept = sections[section].setdefault(rec["id"], rec)
                if kept is not rec and kept != rec:
                    conflicts.append(f"{section} '{rec['id']}' differs in {label}; the first is kept")
        proc_dir = tree["path"] / "procedures"
        if proc_dir.is_dir():
            for f in sorted(proc_dir.glob("*.json")):
                data = f.read_bytes()
                if f.name in procedures and procedures[f.name] != data:
                    conflicts.append(f"procedures/{f.name} differs in {label}; the first is kept")
                procedures.setdefault(f.name, data)

    for key in text_conflict:
        dtc_by[key]["description"] = None
    for key in numeric_conflict:
        dtc_by[key]["numeric_code"] = None
        conflicts.append(f"dtcs.json {dtc_by[key]['display_code']}: numeric codes disagree; left null")

    dtcs = [dtc_by[k] for k in sorted(dtc_by)]
    ecus = [ecu_by[k] for k in sorted(ecu_by)]
    pids = [pid_by[k] for k in sorted(pid_by)]
    services = [svc_by[k] for k in sorted(svc_by)]
    section_lists = {n: [recs[k] for k in sorted(recs)] for n, recs in sections.items() if recs}

    tier = source.compute_tier(pids, ecus)
    if tier == 2 and (services or procedures):
        tier = 3
    # The tier comes from the combined content (ADR-015 section 4), not the lowest input: merging an addressed
    # package with a DTC-only one must not hide the addressing.
    manifest = {
        "format_version": model.SCHEMA_FORMAT_VERSION,
        "id": package_id,
        "name": name,
        "version": version,
        "engine_api_min": model.ENGINE_API_MIN,
        "engine_api_max": model.ENGINE_API_MAX,
        "tier": tier,
        "match": {"makes": [m.strip() for m in makes] if makes else m_makes, "year_min": year_min,
                  "year_max": year_max, "regions": [] if any_region else m_regions,
                  "protocols": [] if any_protocol else m_protocols, "ecu_ids": []},
        "priority": priority if priority is not None else max(t["manifest"].get("priority", 0) for t in trees),
        "capabilities": caps,
        "files": [],
        "source": "Combined by oem-packager from: " + " | ".join(sources),
        "coverage_note": (f"Tier {tier}. Combined from {len(trees)} source trees "
                          f"({', '.join(str(t['manifest'].get('id')) for t in trees)}); "
                          + (f"{len(noted)} DTC descriptions carry a second source's wording as a note."
                             if text_conflicts == "note" else
                             f"{len(text_conflict)} DTC descriptions left null where the sources disagree.")),
    }
    source.apply_extended_manifest(manifest, section_lists)

    if out.exists():
        shutil.rmtree(out)
    source.write_tree(out, manifest=manifest, ecus=ecus, dtcs=dtcs, pids=pids, services=services,
                      vehicles=vehicles, extended=section_lists)
    if procedures:
        (out / "procedures").mkdir()
        for fname, data in procedures.items():
            (out / "procedures" / fname).write_bytes(data)
    errors, warnings = _check(out)
    report = {
        "kind": "combine",
        "package_id": package_id,
        "inputs": [str(t["path"]) for t in trees],
        "counts": {"dtcs": len(dtcs), "dtc_text_conflicts": len(text_conflict), "dtc_text_noted": len(noted),
                   "ecus": len(ecus),
                   "pids": len(pids), "services": len(services)},
        "conflicts": conflicts,
        "errors": errors,
        "warnings": warnings,
    }
    (out / "import_report.json").write_bytes(json_bytes(report))
    return report
