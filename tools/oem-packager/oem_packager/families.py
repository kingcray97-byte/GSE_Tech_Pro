"""Batch generator for the family decision table (``python -m oem_packager generate-families``).

``data/oem-packages/families.json`` is authoritative for each package's identity, match rules, priority, tier,
coverage wording, vehicle entries and source modules. This module:

* reads the read-only vendor coverage folder by path (``<label>.pdx`` or ``<label>_extracted/`` per source label);
* imports each distinct ODX document once, deduplicated by SHA-256, and keeps every label as provenance;
* merges the records under the table's ``merge_policy``;
* for a ``base_package`` family (allison 0.2.0) starts from the shipped base JSON and never regenerates it;
* writes one source tree per family, then builds and validates the ``.gseoem`` with the same rules as any package.

Nothing is written unless every selected family passes. Output is deterministic: sorted collections, fixed zip
timestamps, and no clock values. Only ``import_report.json`` and ``COVERAGE.md`` are developer-side extras.
"""

from __future__ import annotations

import copy
import hashlib
import json
from collections import Counter
from dataclasses import dataclass, field
from pathlib import Path

from . import external_dtc, model, nexiq, odx, source, validate
from .package import PackageError, build_package, json_bytes, validate_path
from .reference import REPO_ROOT

TABLE_SCHEMA_VERSION = 1
OUTPUT_PREFIX = "data/oem-packages/"
MAX_GENERATED_JSON_BYTES = 64 * 1024 * 1024  # must equal generator_rules.max_generated_json_bytes in the table
DEFAULT_TABLE = "data/oem-packages/families.json"
DEFAULT_OUT_ROOT = "data/oem-packages"
PDX_SUFFIX = ".pdx"
FOLDER_SUFFIX = "_extracted"
REQUIRED_FAMILY_KEYS = ("id", "name", "version", "priority", "tier", "output_dir", "import_make", "match", "sources",
                        "component_make", "applicability", "vehicle_entries", "basis")
ID_TRUNCATE = 50  # room for a SHA-1 suffix inside the 64-character id limit


class FamilyError(PackageError):
    """A family table, source, merge or size problem. The message names the family."""


def resolve_path(path: str | Path) -> Path:
    """Relative paths are repo-root relative (the table and the README use repo paths); absolute paths are kept."""
    p = Path(path)
    return p if p.is_absolute() else REPO_ROOT / p


# ---------------------------------------------------------------------------
# Table
# ---------------------------------------------------------------------------

def check_table(table) -> list[str]:
    """Structural problems in families.json. Returns human-readable strings; empty means usable."""
    if not isinstance(table, dict):
        return ["families table must be a JSON object"]
    problems: list[str] = []
    if table.get("schema_version") != TABLE_SCHEMA_VERSION:
        problems.append(f"schema_version must be {TABLE_SCHEMA_VERSION}")
    if not isinstance(table.get("source_root"), str) or not table["source_root"]:
        problems.append("source_root is required")
    suffixes = table.get("coverage_note_suffixes")
    if not isinstance(suffixes, dict) or not {"with_dtcs", "zero_dtc"} <= set(suffixes):
        problems.append("coverage_note_suffixes must define with_dtcs and zero_dtc")
        suffixes = {}
    rules = table.get("generator_rules") if isinstance(table.get("generator_rules"), dict) else {}
    if rules.get("max_generated_json_bytes") != MAX_GENERATED_JSON_BYTES:
        problems.append(f"generator_rules.max_generated_json_bytes must be {MAX_GENERATED_JSON_BYTES}")
    families = table.get("families")
    if not isinstance(families, list) or not families:
        problems.append("families must be a non-empty list")
        return problems

    ids: set[str] = set()
    outs: set[str] = set()
    for index, fam in enumerate(families):
        if not isinstance(fam, dict):
            problems.append(f"families[{index}] must be an object")
            continue
        fid = fam.get("id", f"#{index}")
        prefix = f"family {fid}:"
        missing = [k for k in REQUIRED_FAMILY_KEYS if k not in fam]
        if missing:
            problems.append(f"{prefix} missing {', '.join(missing)}")
            continue
        problem = validate.id_problem(fid, manifest=True)
        if problem:
            problems.append(f"{prefix} id {problem}")
        if fid in ids:
            problems.append(f"{prefix} duplicate family id")
        ids.add(fid)
        if not model.SEMVER_RE.match(str(fam["version"])):
            problems.append(f"{prefix} version '{fam['version']}' is not SemVer")
        if not isinstance(fam["priority"], int) or isinstance(fam["priority"], bool):
            problems.append(f"{prefix} priority must be an integer")
        if fam["tier"] not in model.TIERS:
            problems.append(f"{prefix} tier must be 0-3")
        out = fam["output_dir"]
        if (not isinstance(out, str) or not out.startswith(OUTPUT_PREFIX) or len(out) == len(OUTPUT_PREFIX)
                or ".." in out.split("/") or "\\" in out):
            problems.append(f"{prefix} output_dir must be a folder under {OUTPUT_PREFIX}")
        elif out in outs:
            problems.append(f"{prefix} duplicate output_dir {out}")
        else:
            outs.add(out)
        match = fam["match"]
        if not isinstance(match, dict):
            problems.append(f"{prefix} match must be an object")
        else:
            makes = match.get("makes")
            if not isinstance(makes, list) or not makes or not all(isinstance(m, str) and m.strip() for m in makes):
                problems.append(f"{prefix} match.makes must be a non-empty list of names")
            for region in match.get("regions", []):
                if region not in model.REGIONS:
                    problems.append(f"{prefix} unknown region '{region}'")
            for proto in match.get("protocols", []):
                if proto not in model.PROTOCOLS:
                    problems.append(f"{prefix} unknown protocol '{proto}'")
            if match.get("year_min") is not None or match.get("year_max") is not None:
                problems.append(f"{prefix} years must be null: the table has no applicability years")
        sources = fam["sources"]
        if (not isinstance(sources, list) or not sources or len(set(sources)) != len(sources)
                or not all(isinstance(s, str) and s and not any(c in s for c in "/\\:") and s not in (".", "..")
                           for s in sources)):
            problems.append(f"{prefix} sources must be unique plain module labels")
        if not isinstance(fam["component_make"], bool):
            problems.append(f"{prefix} component_make must be a boolean")
        if "coverage_note" not in fam:
            if "coverage_specific" not in fam or fam.get("coverage_suffix") not in suffixes:
                problems.append(f"{prefix} needs coverage_specific and a coverage_suffix (with_dtcs or zero_dtc)")
        if not isinstance(fam["vehicle_entries"], list):
            problems.append(f"{prefix} vehicle_entries must be a list")
        else:
            for entry in fam["vehicle_entries"]:
                if (not isinstance(entry, dict) or not entry.get("make") or not entry.get("model")
                        or entry.get("region") not in model.REGIONS or not isinstance(entry.get("ecu_ids"), list)):
                    problems.append(f"{prefix} vehicle entry needs make, model, a region and an ecu_ids list")
        base = fam.get("base_package")
        if base is not None and not all(isinstance(base.get(k), str) for k in ("id", "version", "path")):
            problems.append(f"{prefix} base_package needs id, version and path")
        for sd in fam.get("source_documents", []) or []:
            if not isinstance(sd, dict) or sd.get("import_module") not in (sources or []):
                problems.append(f"{prefix} source_documents import_module must be one of its sources")
            elif not set(sd.get("provenance_modules", [])) <= set(sources):
                problems.append(f"{prefix} source_documents provenance_modules must be sources")
    return problems


def load_table(path: Path) -> dict:
    if not path.is_file():
        raise FamilyError(f"families table not found: {path}")
    try:
        table = json.loads(path.read_text(encoding="utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise FamilyError(f"{path.name}: invalid JSON ({exc})") from None
    problems = check_table(table)
    if problems:
        raise FamilyError(f"{path.name} is invalid:\n  " + "\n  ".join(problems))
    return table


def select_families(table: dict, only: list[str] | None) -> list[dict]:
    families = table["families"]
    if only is None:
        return list(families)
    known = {f["id"] for f in families}
    unknown = [i for i in only if i not in known]
    if unknown:
        raise FamilyError(f"unknown family id(s): {', '.join(unknown)} (known: {', '.join(sorted(known))})")
    wanted = set(only)
    return [f for f in families if f["id"] in wanted]


def coverage_note_for(family: dict, table: dict) -> str:
    if "coverage_note" in family:
        return family["coverage_note"]
    return family["coverage_specific"] + " " + table["coverage_note_suffixes"][family["coverage_suffix"]]


# ---------------------------------------------------------------------------
# Reading the vendor folder (read-only)
# ---------------------------------------------------------------------------

@dataclass
class ModuleRead:
    label: str
    path: Path
    src: odx.OdxSource


def read_module(coverage_root: Path, label: str, family_id: str) -> ModuleRead:
    pdx = coverage_root / f"{label}{PDX_SUFFIX}"
    folder = coverage_root / f"{label}{FOLDER_SUFFIX}"
    if pdx.is_file():
        path = pdx
    elif folder.is_dir():
        path = folder
    else:
        raise FamilyError(f"{family_id}: source module '{label}' not found under the coverage root "
                          f"(expected {pdx.name} or {folder.name}/)")
    try:
        src = odx.read_source(path)
    except PackageError as exc:
        raise FamilyError(f"{family_id}: {exc}") from None
    return ModuleRead(label=label, path=path, src=src)


@dataclass
class Document:
    """One distinct ODX document (by SHA-256), with every module label that carries it."""

    sha256: str
    file: str
    labels: list[str] = field(default_factory=list)
    modules: list[odx.OdxModule] = field(default_factory=list)


def distinct_documents(reads: list[ModuleRead]) -> tuple[list[Document], int]:
    """Distinct documents in first-seen (table) order, and the number of module inputs read."""
    docs: dict[str, Document] = {}
    inputs = 0
    for read in reads:
        for part in read.src.parts:
            inputs += 1
            doc = docs.get(part.sha256)
            if doc is None:
                doc = docs[part.sha256] = Document(sha256=part.sha256, file=part.file, modules=list(part.modules))
            if read.label not in doc.labels:
                doc.labels.append(read.label)
    return list(docs.values()), inputs


def verify_source_documents(family: dict, reads: list[ModuleRead], docs: list[Document]) -> None:
    """Check the table's declared document facts against what the files actually contain."""
    fid = family["id"]
    by_label = {r.label: r for r in reads}
    for spec in family.get("source_documents", []) or []:
        imp = spec["import_module"]
        doc = next((d for d in docs if imp in d.labels), None)
        if doc is None:
            raise FamilyError(f"{fid}: import_module {imp} carries no document")
        if sorted(doc.labels) != sorted(spec["provenance_modules"]):
            raise FamilyError(f"{fid}: {imp} is carried by {sorted(doc.labels)}, but the table lists "
                              f"{sorted(spec['provenance_modules'])}")
        if spec.get("identical_sha256"):
            for label in spec["provenance_modules"]:
                shas = {p.sha256 for p in by_label[label].src.parts}
                if shas != {doc.sha256}:
                    raise FamilyError(f"{fid}: {label} does not carry the same document as {imp}")
        if "unique_dtcs" in spec:
            unique = len({d.display_code.upper() for m in doc.modules for d in m.dtcs})
            if unique != spec["unique_dtcs"]:
                raise FamilyError(f"{fid}: {imp} has {unique} unique DTC codes; the table declares "
                                  f"{spec['unique_dtcs']}")


# ---------------------------------------------------------------------------
# Base package (allison 0.1.0 -> 0.2.0)
# ---------------------------------------------------------------------------

@dataclass
class Base:
    path: Path
    manifest: dict
    ecus: list
    dtcs: list
    pids: list


def load_base(family: dict) -> Base:
    fid = family["id"]
    spec = family["base_package"]
    path = resolve_path(spec["path"])
    if not path.is_dir():
        raise FamilyError(f"{fid}: base package folder '{spec['path']}' not found")

    def read(name: str):
        target = path / name
        if not target.is_file():
            raise FamilyError(f"{fid}: base package is missing {name}")
        try:
            return json.loads(target.read_text(encoding="utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            raise FamilyError(f"{fid}: base {name} is invalid JSON ({exc})") from None

    manifest = read(model.MANIFEST_NAME)
    if manifest.get("id") != spec["id"] or manifest.get("version") != spec["version"]:
        raise FamilyError(f"{fid}: base package is {manifest.get('id')} {manifest.get('version')}; the table expects "
                          f"{spec['id']} {spec['version']}")
    content = {"ecus.json": read("ecus.json"), "dtcs.json": read("dtcs.json"), "pids.json": read("pids.json"),
               "services.json": read("services.json"), "vehicles.json": read("vehicles.json")}
    m_errors, _ = validate.validate_manifest(manifest)
    c_errors, _ = validate.validate_content(manifest, content)
    if m_errors or c_errors:
        raise FamilyError(f"{fid}: base package is invalid: " + "; ".join(m_errors + c_errors))
    if content["services.json"]:
        raise FamilyError(f"{fid}: base package has service templates, which this generator does not carry forward")
    return Base(path=path, manifest=manifest, ecus=copy.deepcopy(content["ecus.json"]),
                dtcs=copy.deepcopy(content["dtcs.json"]), pids=copy.deepcopy(content["pids.json"]))


# ---------------------------------------------------------------------------
# Mapping documents to records
# ---------------------------------------------------------------------------

def _ecu_records(docs: list[Document], protocols: list[str], base_ecus: list[dict]) -> list[dict]:
    used = {e["id"].lower() for e in base_ecus}
    counts = Counter(odx.ecu_token(m.container_id).lower() for d in docs for m in d.modules)
    out: list[dict] = []
    for doc in docs:
        origin = doc.labels[0]
        for mod in doc.modules:
            plain = odx.ecu_token(mod.container_id)
            shared = counts[plain.lower()] > 1
            eid = odx.ecu_token(f"{origin}.{mod.container_id}") if shared else plain
            candidate, n = eid, 1
            while candidate.lower() in used:
                candidate = odx.ecu_token(f"{eid}.{n}")
                n += 1
            used.add(candidate.lower())
            note = f"ODX {', '.join(doc.labels)} / {doc.file}: DIAG-LAYER-CONTAINER {mod.container_id}; " \
                   f"addressing {model.TODO_SPEC}"
            if shared:
                note += f"; container id shared by several modules, so the id is qualified with {origin}"
            if mod.protocol_sdg:
                note += f"; ODX SDG protocol {', '.join(mod.protocol_sdg)} (recorded, not mapped)"
            out.append({
                "id": candidate, "name": mod.name, "description": None, "request_id": None, "response_id": None,
                "target_address": None, "source_address": None, "protocols": list(protocols), "source": note,
            })
    return sorted(out, key=lambda e: e["id"])


def _dtc_records(docs: list[Document], conflicts: list[str], non_integer: list[str]
                 ) -> tuple[list[dict], dict[str, list[str]]]:
    """DTC rows keyed by display code (case-insensitive). Disagreeing numeric codes or TEXT stay null and are reported."""
    acc: dict[str, dict] = {}
    for doc in docs:
        for mod in doc.modules:
            for d in mod.dtcs:
                key = d.display_code.upper()
                a = acc.get(key)
                if a is None:
                    a = acc[key] = {"display": d.display_code, "numerics": {}, "texts": {}, "labels": [],
                                    "modules": [], "spellings": set()}
                a["spellings"].add(d.display_code)
                if d.trouble_code is not None:
                    a["numerics"].setdefault(d.trouble_code, [])
                    for label in doc.labels:
                        if label not in a["numerics"][d.trouble_code]:
                            a["numerics"][d.trouble_code].append(label)
                elif d.raw_trouble_code is not None:
                    note = f"{d.display_code}: TROUBLE-CODE '{d.raw_trouble_code}' is not an integer ({', '.join(doc.labels)})"
                    if note not in non_integer:
                        non_integer.append(note)
                text = odx.genuine_description(d.text, d.display_code, d.raw_trouble_code)
                if text is not None:
                    a["texts"].setdefault(text, [])
                    for label in doc.labels:
                        if label not in a["texts"][text]:
                            a["texts"][text].append(label)
                for label in doc.labels:
                    if label not in a["labels"]:
                        a["labels"].append(label)
                if mod.name not in a["modules"]:
                    a["modules"].append(mod.name)

    records: list[dict] = []
    labels_by_code: dict[str, list[str]] = {}
    for a in sorted(acc.values(), key=lambda x: x["display"]):
        display = a["display"]
        numerics = a["numerics"]
        if len(numerics) > 1:
            detail = "; ".join(f"{v} from {', '.join(labels)}" for v, labels in sorted(numerics.items()))
            conflicts.append(f"DTC {display}: numeric trouble code differs ({detail}); numeric_code left null")
            numeric = None
        else:
            numeric = str(next(iter(numerics))) if numerics else None
        texts = a["texts"]
        if len(texts) > 1:
            detail = "; ".join(f"'{t}' from {', '.join(labels)}" for t, labels in sorted(texts.items()))
            conflicts.append(f"DTC {display}: ODX TEXT differs ({detail}); description left null")
            description = None
        else:
            description = next(iter(texts)) if texts else None
        note = ("description from ODX TEXT" if description is not None
                else "ODX TEXT repeats the display code, so no description")
        if len(a["spellings"]) > 1:
            note += "; display code spelled differently: " + ", ".join(sorted(a["spellings"]))
        labels_by_code[display] = list(a["labels"])
        records.append({
            "display_code": display, "numeric_code": numeric, "description": description, "system": None,
            "severity": None, "spn": None, "fmi": None, "protocol": None,
            "source": (f"ODX {', '.join(a['labels'])}: DTC in {len(a['modules'])} module(s): "
                       f"{odx._join_names(a['modules'])}; {note}; numeric trouble code from TROUBLE-CODE; "
                       "no SPN/FMI, severity or units in ODX"),
        })
    return records, labels_by_code


def _merge_base_dtcs(base_dtcs: list[dict], new: list[dict], labels_by_code: dict[str, list[str]],
                     conflicts: list[str], base_notes: list[str]) -> list[dict]:
    """Allison collision rules: the base row and its description are kept; numeric codes that do not match are null."""
    index = {d["display_code"].upper(): d for d in base_dtcs}
    out = list(base_dtcs)
    for rec in new:
        display = rec["display_code"]
        labels = ", ".join(labels_by_code.get(display, []))
        b = index.get(display.upper())
        if b is None:
            out.append(rec)
            continue
        if rec["description"] is not None:
            if b["description"] is None:
                b["description"] = rec["description"]
                base_notes.append(f"DTC {b['display_code']}: base description was null; filled from {labels} ODX TEXT")
            elif b["description"] != rec["description"]:
                base_notes.append(f"DTC {b['display_code']}: {labels} ODX TEXT '{rec['description']}' differs from the "
                                  "retained base description; base kept")
        wn, bn = rec["numeric_code"], b["numeric_code"]
        if wn is not None and wn != bn:
            if bn is None:
                conflicts.append(f"DTC {b['display_code']}: family-specific numeric trouble code {wn} from {labels} "
                                 "is not applied to the base row (base has none); numeric_code left null")
            else:
                conflicts.append(f"DTC {b['display_code']}: base numeric {bn} differs from {labels} numeric {wn}; "
                                 "numeric_code left null")
                b["numeric_code"] = None
        b["source"] = f"{b['source']} || {rec['source']}"
        base_notes.append(f"DTC {b['display_code']}: base row retained; {labels} appended to provenance")
    return sorted(out, key=lambda r: r["display_code"])


def _pid_groups(docs: list[Document]) -> dict[str, dict[str, dict]]:
    """PID names grouped by the lowercase safe id, then by exact name (first-seen order)."""
    groups: dict[str, dict[str, dict]] = {}
    for doc in docs:
        for mod in doc.modules:
            for dop in mod.dops:
                base_id = nexiq.safe_id(dop.short_name)
                names = groups.setdefault(base_id, {})
                entry = names.get(dop.short_name)
                if entry is None:
                    entry = names[dop.short_name] = {"sigs": [], "labels": [], "modules": []}
                sig = dop.signature()
                if sig not in entry["sigs"]:
                    entry["sigs"].append(sig)
                for label in doc.labels:
                    if label not in entry["labels"]:
                        entry["labels"].append(label)
                if mod.name not in entry["modules"]:
                    entry["modules"].append(mod.name)
    return groups


def _suffixed_id(base_id: str, name: str, used: set[str]) -> str:
    digest = hashlib.sha1(name.encode("utf-8")).hexdigest()[:8]
    candidate = f"{base_id[:ID_TRUNCATE]}_{digest}"
    n = 1
    while candidate in used:
        candidate = f"{base_id[:ID_TRUNCATE]}_{digest}_{n}"
        n += 1
    return candidate


def _pid_records(groups: dict[str, dict[str, dict]], base_pids: list[dict], conflicts: list[str],
                 base_notes: list[str]) -> list[dict]:
    """Same id and same name: one row with joined provenance. Same id, different name: a source-scoped id, reported."""
    used = {p["id"] for p in base_pids}
    base_by_id = {p["id"]: p for p in base_pids}
    out: list[dict] = []
    for base_id in sorted(groups):
        names = groups[base_id]
        for name, entry in names.items():
            labels = ", ".join(entry["labels"])
            existing = base_by_id.get(base_id)
            if existing is not None and existing["name"] == name:
                existing["source"] = f"{existing['source']} || also ODX {labels}"
                base_notes.append(f"PID {base_id}: same name '{name}' in {labels}; base row retained, provenance joined")
                continue
            if base_id not in used:
                candidate = base_id
            else:
                candidate = _suffixed_id(base_id, name, used)
                if existing is not None:
                    conflicts.append(f"PID {base_id}: '{name}' ({labels}) differs from the retained base name "
                                     f"'{existing['name']}'; retained as {candidate}")
                else:
                    conflicts.append(f"PID {base_id}: '{name}' differs from '{next(iter(names))}'; retained as {candidate}")
            used.add(candidate)
            sigs = entry["sigs"]
            if len(sigs) == 1:
                hint = odx._hint(sigs[0])
            else:
                hint = "ODX definitions differ across documents, hint omitted"
                conflicts.append(f"PID {name}: ODX bit length/type/limits differ across documents; hint omitted")
            out.append({
                "id": candidate, "name": name, "description": None, "unit": None, "scaling_kind": "linear",
                "scale": None, "offset": None, "enum_values": [], "bits": [],
                "source": (f"ODX data object in {len(entry['modules'])} module(s): "
                           f"{odx._join_names(entry['modules'])}; from {labels}; {hint}; "
                           f"units and scaling not in ODX ({model.TODO_SPEC})"),
            })
    return out


# ---------------------------------------------------------------------------
# One family -> content (in memory; nothing written)
# ---------------------------------------------------------------------------

@dataclass
class Content:
    family_id: str
    version: str
    tier: int
    out_dir: Path
    manifest: dict
    ecus: list
    dtcs: list
    pids: list
    vehicles: list
    report: dict
    coverage_md: str
    problems: list[str]
    warnings: list[str]


def _size_problems(files: dict[str, object]) -> list[str]:
    out = []
    for name, obj in files.items():
        size = len(json_bytes(obj))
        if size > MAX_GENERATED_JSON_BYTES:
            out.append(f"{name} is {size} bytes, over the {MAX_GENERATED_JSON_BYTES}-byte cap; split the family "
                       "along a real matchable boundary (not truncated)")
    return out


def build_content(family: dict, table: dict, coverage_root: Path, out_root: Path) -> Content:
    fid = family["id"]
    reads = [read_module(coverage_root, label, fid) for label in family["sources"]]
    docs, inputs = distinct_documents(reads)
    verify_source_documents(family, reads, docs)
    base = load_base(family) if family.get("base_package") else None
    protocols = list(family["match"]["protocols"])

    conflicts: list[str] = []
    base_notes: list[str] = []
    non_integer: list[str] = []
    base_ecus = base.ecus if base else []
    base_dtcs = base.dtcs if base else []
    base_pids = base.pids if base else []

    ecus = base_ecus + _ecu_records(docs, protocols, base_ecus)
    dtc_new, labels_by_code = _dtc_records(docs, conflicts, non_integer)
    external_rows = 0
    external_added = 0
    external_source = None
    if family.get("external_dtc"):
        try:
            ext_rows, external_source = external_dtc.load_rows(family, table)
        except external_dtc.ExternalDtcError as exc:
            raise FamilyError(str(exc)) from None
        external_rows = len(ext_rows)
        dtc_new, external_added = external_dtc.merge_into(
            dtc_new, ext_rows, fid, external_source, conflicts)
    dtcs = (_merge_base_dtcs(base_dtcs, dtc_new, labels_by_code, conflicts, base_notes) if base
            else dtc_new)
    pids = sorted(base_pids + _pid_records(_pid_groups(docs), base_pids, conflicts, base_notes),
                  key=lambda p: p["id"])
    vehicles = copy.deepcopy(family["vehicle_entries"])
    tier = source.compute_tier(pids, ecus)

    labels_text = ", ".join(family["sources"])
    doc_text = "; ".join(f"{d.file} (labels {', '.join(d.labels)})" for d in docs)
    if base:
        src_text = (f"{str(base.manifest.get('source', '')).rstrip('.')}; ODX {doc_text} imported into {family['version']} "
                    f"(developer-side import from {table['source_root']}); vendor pipeline output; "
                    "no vendor binaries bundled; Reference/ not copied")
    else:
        src_text = (f"ODX 2.2 PDX/ODX-D modules (developer-side import from {table['source_root']}; "
                    f"{labels_text}); vendor pipeline output; no vendor binaries bundled; Reference/ not copied")
    manifest = {
        "format_version": model.SCHEMA_FORMAT_VERSION,
        "id": fid,
        "name": family["name"],
        "version": family["version"],
        "engine_api_min": model.ENGINE_API_MIN,
        "engine_api_max": model.ENGINE_API_MAX,
        "tier": tier,
        "match": {
            "makes": list(family["match"]["makes"]),
            "year_min": None,
            "year_max": None,
            "regions": list(family["match"].get("regions", [])),
            "protocols": protocols,
            "ecu_ids": [],
        },
        "priority": family["priority"],
        "capabilities": ["read_dtc"] if dtcs else [],
        "files": [],
        "source": src_text,
        "coverage_note": coverage_note_for(family, table),
    }

    problems: list[str] = []
    if tier != family["tier"]:
        problems.append(f"table says tier {family['tier']} but the content supports tier {tier}")
    m_errors, m_warnings = validate.validate_manifest(manifest)
    c_errors, c_warnings = validate.validate_content(manifest, {
        "ecus.json": ecus, "dtcs.json": dtcs, "pids.json": pids, "services.json": [], "vehicles.json": vehicles,
    })
    problems += m_errors + c_errors

    counts = {
        "source_labels": len(family["sources"]),
        "module_inputs": inputs,
        "distinct_documents": len(docs),
        "deduplicated_inputs": inputs - len(docs),
        "input_dtc_rows_all_labels": sum(len(m.dtcs) for r in reads for p in r.src.parts for m in p.modules),
        "input_pid_rows_all_labels": sum(len(m.dops) for r in reads for p in r.src.parts for m in p.modules),
        "unique_dtc_codes": len(dtcs),
        "dtc_with_numeric_code": sum(1 for d in dtcs if d["numeric_code"] is not None),
        "dtc_with_description": sum(1 for d in dtcs if d["description"] is not None),
        "unique_pid_names": len(pids),
        "pid_with_unit": sum(1 for p in pids if p.get("unit")),
        "ecus": len(ecus),
        "base_ecus": len(base_ecus),
        "base_dtcs": len(base_dtcs),
        "base_pids": len(base_pids),
        "vehicles": len(vehicles),
        "services": 0,
    }
    report = {
        "kind": "family",
        "family_id": fid,
        "name": family["name"],
        "version": family["version"],
        "table_schema_version": TABLE_SCHEMA_VERSION,
        "source_root": table["source_root"],
        "import_make": family["import_make"],
        "tier": tier,
        "base_package": ({"id": base.manifest["id"], "version": base.manifest["version"],
                          "path": family["base_package"]["path"]} if base else None),
        "sources": [{
            "label": r.label,
            "file": r.path.name,
            "kind": r.src.kind,
            "file_sha256": r.src.sha256,
            "documents": [p.sha256 for p in r.src.parts],
            "dtc_rows": sum(len(m.dtcs) for p in r.src.parts for m in p.modules),
            "pid_rows": sum(len(m.dops) for p in r.src.parts for m in p.modules),
            "unlisted_odx_d": r.src.unlisted,
            "unsupported_index_entries": r.src.unsupported,
        } for r in reads],
        "documents": [{
            "sha256": d.sha256,
            "file": d.file,
            "labels": list(d.labels),
            "modules": [m.name for m in d.modules],
            "dtc_rows": sum(len(m.dtcs) for m in d.modules),
            "pid_rows": sum(len(m.dops) for m in d.modules),
        } for d in docs],
        "counts": counts,
        "external_dtc_rows": external_rows,
        "external_dtc_added": external_added,
        "external_dtc_source": external_source,
        "dtc_without_display_code": sum(m.dtc_without_display for d in docs for m in d.modules),
        "dop_without_name": sum(m.dop_without_name for d in docs for m in d.modules),
        "conflicts_left_null": conflicts,
        "base_collisions": base_notes,
        "non_integer_trouble_codes": non_integer,
    }
    suffix_text = table["coverage_note_suffixes"].get(family.get("coverage_suffix"), "")
    coverage_md = render_coverage(family, manifest, report, suffix_text)

    json_files = {"manifest.json": manifest, "ecus.json": ecus, "dtcs.json": dtcs, "pids.json": pids,
                  "services.json": [], "vehicles.json": vehicles, "import_report.json": report}
    problems += _size_problems(json_files)
    rel = family["output_dir"][len(OUTPUT_PREFIX):]
    return Content(family_id=fid, version=family["version"], tier=tier, out_dir=out_root / rel,
                   manifest=manifest, ecus=ecus, dtcs=dtcs, pids=pids, vehicles=vehicles, report=report,
                   coverage_md=coverage_md, problems=problems, warnings=m_warnings + c_warnings)


def render_coverage(family: dict, manifest: dict, report: dict, suffix_text: str) -> str:
    c = report["counts"]
    lines = [
        f"# Coverage: {manifest['id']} {manifest['version']}",
        "",
        "Generated by `tools/oem-packager` (`python -m oem_packager generate-families`) from the read-only vendor "
        "coverage folder (developer-side). Do not edit by hand; regenerate with that command.",
        "",
        f"**Tier {manifest['tier']}** (quality badge). Tier is computed from the content, not asserted. "
        f"`families.json` declares tier {family['tier']}.",
        "",
        "| Tier | Requirement | Met? |",
        "|---|---|---|",
        f"| 0 | DTC descriptions | {'yes' if c['dtc_with_description'] else 'no'} "
        f"({c['dtc_with_description']} of {c['unique_dtc_codes']} codes) |",
        f"| 1 | PID names **and units** | no ({c['pid_with_unit']} units; names present for "
        f"{c['unique_pid_names']} PIDs) |",
        "| 2 | ECU addressing + live-data requests | no (addressing null, `TODO: needs spec from manual`) |",
        "| 3 | Procedures / actuator tests | no (none in the ODX data) |",
        "",
        "## Coverage note",
        "",
        manifest["coverage_note"],
        "",
        "## Counts",
        "",
        f"- Source labels: **{c['source_labels']}**; ODX module inputs read: {c['module_inputs']}; "
        f"distinct ODX documents imported: **{c['distinct_documents']}**; inputs not imported again "
        f"(byte-identical): {c['deduplicated_inputs']}",
        f"- DTC display codes (unique): **{c['unique_dtc_codes']}**; with numeric trouble code: "
        f"{c['dtc_with_numeric_code']}; with description: {c['dtc_with_description']}",
        f"- PIDs (unique names): **{c['unique_pid_names']}**; with unit: {c['pid_with_unit']}",
        f"- ECUs: {c['ecus']} (ODX DIAG-LAYER-CONTAINER modules"
        + (f", including {c['base_ecus']} from the base package" if c["base_ecus"] else "") + "); addressing null",
        "- Services: 0",
        f"- Vehicles: {c['vehicles']} entries from `families.json` (component-level or source-labelled; not verified "
        "OEM vehicle applications)",
        "",
        "Per-source counts are import inputs. A label that shares a document with another label is not counted again "
        "in the unique totals.",
        "",
        "## Source modules",
        "",
        "| Label | Source file | Module rows (DTC / PID) | Document SHA-256 |",
        "|---|---|---|---|",
    ]
    for s in report["sources"]:
        lines.append(f"| {s['label']} | {s['file']} | {s['dtc_rows']} / {s['pid_rows']} | "
                     f"{', '.join(s['documents'])} |")
    lines += [
        "",
        "## Documents imported",
        "",
        "| SHA-256 | Module file | Provenance labels | DTC rows | PID rows |",
        "|---|---|---|---|---|",
    ]
    for d in report["documents"]:
        lines.append(f"| {d['sha256']} | {d['file']} | {', '.join(d['labels'])} | {d['dtc_rows']} | {d['pid_rows']} |")
    lines += ["", "## Conflicts left null", ""]
    lines += [f"- {item}" for item in report["conflicts_left_null"]] or ["- none"]
    if report["base_collisions"]:
        lines += ["", "## Base package collisions", ""]
        lines += [f"- {item}" for item in report["base_collisions"]]
    if report["non_integer_trouble_codes"]:
        lines += ["", "## Non-integer trouble codes (kept as null)", ""]
        lines += [f"- {item}" for item in report["non_integer_trouble_codes"]]
    lines += ["", "## Limitations", ""]
    if suffix_text:
        lines.append(suffix_text)
    else:
        lines.append("See the coverage note above; it is the complete limitation statement for this package.")
    lines += [
        "",
        "## Not in the data (stays null / TODO)",
        "",
        "- CAN addressing, J1939 addresses, UDS DIDs, request templates, PID units, scaling, offsets and enums",
        "- DTC SPN/FMI, severity, descriptions other than ODX TEXT that says more than the code",
        "- Procedures, actuator tests, safety warning texts",
        "- Model, year and engine applicability",
        "",
    ]
    return "\n".join(lines)


# ---------------------------------------------------------------------------
# Writing, building, validating
# ---------------------------------------------------------------------------

def _write_and_build(content: Content) -> dict:
    source.write_tree(
        content.out_dir, manifest=content.manifest, ecus=content.ecus, dtcs=content.dtcs, pids=content.pids,
        services=[], vehicles=content.vehicles,
        extras={"import_report.json": json_bytes(content.report),
                "COVERAGE.md": content.coverage_md.encode("utf-8")},
    )
    gseoem = content.out_dir / f"{content.family_id}-{content.version}.gseoem"
    try:
        built = build_package(content.out_dir, gseoem)
    except PackageError as exc:
        raise FamilyError(f"{content.family_id}: build refused: {exc}") from None
    report = validate_path(gseoem)
    if not report.ok:
        gseoem.unlink(missing_ok=True)
        raise FamilyError(f"{content.family_id}: built package does not validate: " + "; ".join(report.errors))
    return {
        "id": content.family_id,
        "version": content.version,
        "tier": content.tier,
        "dtcs": report.counts.get("dtcs", 0),
        "pids": report.counts.get("pids", 0),
        "ecus": report.counts.get("ecus", 0),
        "vehicles": report.counts.get("vehicles", 0),
        "out_dir": _display_path(content.out_dir),
        "gseoem": _display_path(gseoem),
        "bytes": built["bytes"],
        "sha256": built["sha256"],
        "validate_ok": report.ok,
        "errors": report.errors,
        "warnings": report.warnings + content.warnings,
    }


def _display_path(path: Path) -> str:
    try:
        return path.resolve().relative_to(REPO_ROOT.resolve()).as_posix()
    except ValueError:
        return str(path)


def generate_families(*, families_path: str | Path = DEFAULT_TABLE, coverage_root: str | Path | None = None,
                      only: list[str] | None = None, out_root: str | Path = DEFAULT_OUT_ROOT) -> list[dict]:
    """Generate, build and validate every selected family. Writes nothing if any family fails."""
    table = load_table(resolve_path(families_path))
    root = resolve_path(coverage_root) if coverage_root is not None else resolve_path(table["source_root"])
    if not root.is_dir():
        raise FamilyError(f"coverage root not found: {root}")
    out = resolve_path(out_root)
    selected = select_families(table, only)

    contents: list[Content] = []
    errors: list[str] = []
    for fam in selected:
        try:
            content = build_content(fam, table, root, out)
        except FamilyError as exc:
            errors.append(str(exc))
            continue
        errors += [f"{content.family_id}: {p}" for p in content.problems]
        contents.append(content)
    if errors:
        raise FamilyError("nothing was written; fix these first:\n  " + "\n  ".join(errors))
    return [_write_and_build(c) for c in contents]
