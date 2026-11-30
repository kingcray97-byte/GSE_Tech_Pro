"""ASAM ODX 2.2 reader for PDX packages and extracted ODX-D folders (developer-side, stdlib only).

Reads what the vendor pipeline writes under Reference/Heavy duty OEM/output/coverage: a .pdx zip (index.xml plus
*.odx-d) or the extracted folder with the same files. Nothing is copied, unpacked to disk, or bundled. odxtools is
deliberately not used and must never become a dependency.

What ODX gives (measured on the 230 coverage modules, 2026-11-28): each DTC has a DISPLAY-TROUBLE-CODE, a numeric
TROUBLE-CODE and a TEXT that repeats the display code (so no descriptions). Each DATA-OBJECT-PROP has a name, a coded
type, a bit length and sometimes constraint limits. ODX has no units, scaling, CAN addressing or requests, so packages
built from it are tier 0. Anything the file does not state stays null (AGENTS.md rule 5).

Every refusal raises PackageError with the file name, so the CLI can print it and exit non-zero.
"""

from __future__ import annotations

import hashlib
import re
import xml.etree.ElementTree as ET
import zipfile
from collections import Counter
from dataclasses import dataclass, field
from pathlib import Path

from . import model, nexiq
from .package import PackageError

INDEX_NAME = "index.xml"
MODULE_SUFFIX = ".odx-d"
PDX_SUFFIX = ".pdx"
MAX_INDEX_BYTES = 1024 * 1024
MAX_MODULE_BYTES = 32 * 1024 * 1024
MAX_COMPRESSION_RATIO = 200
RATIO_CHECK_MIN_BYTES = 1024 * 1024
# A 12-hex-digit family id is a vendor numeric id (e.g. 800023000000), not a family name.
ANONYMOUS_RE = re.compile(r"^[0-9A-Fa-f]{12}$")
DIGITS_RE = re.compile(r"^[0-9]+$")
LIST_LIMIT = 5  # module names shown in a source string before "+N more"


@dataclass(frozen=True)
class OdxDtc:
    display_code: str
    trouble_code: int | None  # TROUBLE-CODE as an integer; None when missing or not an integer
    raw_trouble_code: str | None  # TROUBLE-CODE as written in the file
    text: str | None  # TEXT as written in the file
    short_name: str | None


@dataclass(frozen=True)
class OdxDop:
    short_name: str
    base_type: str | None
    bit_length: int | None
    category: str | None
    coded_limits: tuple[str | None, str | None] | None  # INTERNAL-CONSTR LOWER/UPPER, as written
    physical_limits: tuple[str | None, str | None] | None  # PHYS-CONSTR LOWER/UPPER, as written

    def signature(self) -> tuple:
        return (self.bit_length, self.base_type, self.category, self.coded_limits, self.physical_limits)


@dataclass
class OdxModule:
    """One DIAG-LAYER-CONTAINER. Becomes one ECU."""

    container_id: str
    name: str  # SHORT-NAME of the container (the module name)
    dtcs: list[OdxDtc]
    dops: list[OdxDop]
    protocol_sdg: list[str]  # SDG SI="PROTOCOL" values, recorded as text only (not mapped to ProtocolType)
    dtc_without_display: int
    dop_without_name: int


@dataclass
class OdxPart:
    """One *.odx-d file, with every container it holds."""

    file: str
    sha256: str
    modules: list[OdxModule]


@dataclass
class OdxSource:
    """A .pdx file or an extracted folder."""

    label: str  # file name or folder name (no path)
    kind: str  # "pdx" or "folder"
    sha256: str  # of the .pdx file, or of index.xml for a folder
    parts: list[OdxPart]
    unlisted: list[str] = field(default_factory=list)  # *.odx-d present but not listed in index.xml
    unsupported: list[str] = field(default_factory=list)  # index.xml entries that are not ODX-D modules


@dataclass
class Mapped:
    ecus: list[dict]
    dtcs: list[dict]
    pids: list[dict]
    vehicles: list[dict]
    report: dict
    stats: dict
    protocols: list[str]


# ---------------------------------------------------------------------------
# Reading
# ---------------------------------------------------------------------------

def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _safe_rel(name: str) -> bool:
    """A relative package path with no traversal, drive letters, or backslashes."""
    if not name or "\\" in name or name.startswith("/") or ":" in name:
        return False
    return all(part not in ("", ".", "..") for part in name.split("/"))


def _text(el: ET.Element | None, path: str) -> str | None:
    if el is None:
        return None
    found = el.find(path)
    if found is None or found.text is None:
        return None
    value = found.text.strip()
    return value or None


def _parse_xml(data: bytes, label: str) -> ET.Element:
    if b"<!DOCTYPE" in data or b"<!ENTITY" in data:
        raise PackageError(f"{label}: DOCTYPE or ENTITY declarations are not accepted in ODX")
    try:
        return ET.fromstring(data)
    except ET.ParseError as exc:
        raise PackageError(f"{label}: malformed XML, the file is not well-formed ({exc})") from None


def _index_entries(data: bytes, label: str) -> tuple[list[str], list[str]]:
    """(module file names in index order, other index entries). Refuses an index with no modules."""
    root = _parse_xml(data, f"{label}: {INDEX_NAME}")
    if root.tag != "CATALOG":
        raise PackageError(f"{label}: {INDEX_NAME} root element is <{root.tag}>, expected <CATALOG>")
    modules: list[str] = []
    other: list[str] = []
    for el in root.iter("FILE"):
        name = (el.text or "").strip()
        if not name:
            raise PackageError(f"{label}: {INDEX_NAME} has an empty FILE entry")
        if not _safe_rel(name):
            raise PackageError(f"{label}: {INDEX_NAME} lists an unsafe file name '{name}'")
        target = modules if name.lower().endswith(MODULE_SUFFIX) else other
        if name not in target:
            target.append(name)
    if not modules:
        raise PackageError(f"{label}: {INDEX_NAME} lists no {MODULE_SUFFIX} module")
    return modules, other


def _limits(el: ET.Element, constr: str) -> tuple[str | None, str | None] | None:
    node = el.find(constr)
    if node is None:
        return None
    lower = _text(node, "LOWER-LIMIT")
    upper = _text(node, "UPPER-LIMIT")
    if lower is None and upper is None:
        return None
    return (lower, upper)


def _int_or_none(raw: str | None) -> int | None:
    return int(raw) if raw is not None and DIGITS_RE.match(raw) else None


def _container(c: ET.Element, label: str) -> OdxModule:
    cid = (c.get("ID") or "").strip()
    name = _text(c, "SHORT-NAME") or cid
    if not name:
        raise PackageError(f"{label}: DIAG-LAYER-CONTAINER has neither a SHORT-NAME nor an ID")

    dtcs: list[OdxDtc] = []
    dtc_without_display = 0
    for d in c.iter("DTC"):
        display = _text(d, "DISPLAY-TROUBLE-CODE")
        if display is None:
            dtc_without_display += 1
            continue
        raw = _text(d, "TROUBLE-CODE")
        dtcs.append(OdxDtc(
            display_code=display,
            trouble_code=_int_or_none(raw),
            raw_trouble_code=raw,
            text=_text(d, "TEXT"),
            short_name=_text(d, "SHORT-NAME"),
        ))

    dops: list[OdxDop] = []
    dop_without_name = 0
    for p in c.iter("DATA-OBJECT-PROP"):
        short = _text(p, "SHORT-NAME")
        if short is None:
            dop_without_name += 1
            continue
        coded_type = p.find("DIAG-CODED-TYPE")
        dops.append(OdxDop(
            short_name=short,
            base_type=coded_type.get("BASE-DATA-TYPE") if coded_type is not None else None,
            bit_length=_int_or_none(_text(p, "DIAG-CODED-TYPE/BIT-LENGTH")),
            category=_text(p, "COMPU-METHOD/CATEGORY"),
            coded_limits=_limits(p, "INTERNAL-CONSTR"),
            physical_limits=_limits(p, "PHYS-CONSTR"),
        ))

    protocols: list[str] = []
    for sdg in c.iter("SDG"):
        if sdg.get("SI") != "PROTOCOL":
            continue
        for sd in sdg.iter("SD"):
            value = (sd.text or "").strip()
            if value and value not in protocols:
                protocols.append(value)

    return OdxModule(
        container_id=cid or name,
        name=name,
        dtcs=dtcs,
        dops=dops,
        protocol_sdg=protocols,
        dtc_without_display=dtc_without_display,
        dop_without_name=dop_without_name,
    )


def parse_module(data: bytes, label: str) -> list[OdxModule]:
    """Parse one *.odx-d file. One module per DIAG-LAYER-CONTAINER. Refuses malformed or non-ODX input."""
    root = _parse_xml(data, label)
    if root.tag != "ODX":
        raise PackageError(f"{label}: root element is <{root.tag}>, expected <ODX>")
    containers = list(root.iter("DIAG-LAYER-CONTAINER"))
    if not containers:
        raise PackageError(f"{label}: no DIAG-LAYER-CONTAINER, so there is no module to import")
    return [_container(c, label) for c in containers]


def _part(file: str, data: bytes, label: str) -> OdxPart:
    if len(data) > MAX_MODULE_BYTES:
        raise PackageError(f"{label}: {file} is too large ({len(data)} bytes)")
    return OdxPart(file=file, sha256=_sha256_bytes(data), modules=parse_module(data, f"{label}: {file}"))


def _read_pdx(path: Path) -> OdxSource:
    label = path.name
    try:
        zf = zipfile.ZipFile(path)
    except (zipfile.BadZipFile, OSError) as exc:
        raise PackageError(f"{label}: not a readable .pdx (zip) file ({exc})") from None
    with zf:
        infos_list = zf.infolist()
        infos = {info.filename: info for info in infos_list}
        if len(infos) != len(infos_list):
            raise PackageError(f"{label}: the .pdx has duplicate entry names")
        if INDEX_NAME not in infos:
            raise PackageError(f"{label}: no {INDEX_NAME} at the top level, so this is not a PDX package")

        def read(name: str) -> bytes:
            info = infos[name]
            if info.file_size > MAX_MODULE_BYTES:
                raise PackageError(f"{label}: entry '{name}' is too large ({info.file_size} bytes)")
            if (info.file_size > RATIO_CHECK_MIN_BYTES and info.compress_size
                    and info.file_size / info.compress_size > MAX_COMPRESSION_RATIO):
                raise PackageError(f"{label}: entry '{name}' has a suspicious compression ratio")
            try:
                return zf.read(info)
            except (zipfile.BadZipFile, RuntimeError, NotImplementedError, OSError) as exc:
                raise PackageError(f"{label}: entry '{name}' cannot be read ({exc})") from None

        index_data = read(INDEX_NAME)
        module_names, other = _index_entries(index_data, label)
        for name in module_names:
            if name not in infos:
                raise PackageError(f"{label}: {INDEX_NAME} lists '{name}' but the package has no such entry")
        unlisted = sorted(n for n in infos if n.lower().endswith(MODULE_SUFFIX) and n not in module_names)
        parts = [_part(name, read(name), label) for name in module_names]

    return OdxSource(label=label, kind="pdx", sha256=_sha256_file(path), parts=parts,
                     unlisted=unlisted, unsupported=other)


def _read_folder(path: Path) -> OdxSource:
    label = path.name
    index_path = path / INDEX_NAME
    if not index_path.is_file():
        raise PackageError(f"{label}: no {INDEX_NAME} in this folder, so it is not an extracted PDX")
    if index_path.stat().st_size > MAX_INDEX_BYTES:
        raise PackageError(f"{label}: {INDEX_NAME} is too large")
    index_data = index_path.read_bytes()
    module_names, other = _index_entries(index_data, label)
    root_resolved = path.resolve()
    parts: list[OdxPart] = []
    for name in module_names:
        target = path / name
        if not target.is_file():
            raise PackageError(f"{label}: {INDEX_NAME} lists '{name}' but the folder has no such file")
        try:
            target.resolve().relative_to(root_resolved)
        except ValueError:
            raise PackageError(f"{label}: '{name}' resolves outside the folder") from None
        if target.stat().st_size > MAX_MODULE_BYTES:
            raise PackageError(f"{label}: {name} is too large")
        parts.append(_part(name, target.read_bytes(), label))
    unlisted = sorted(p.name for p in path.iterdir()
                      if p.is_file() and p.name.lower().endswith(MODULE_SUFFIX) and p.name not in module_names)
    return OdxSource(label=label, kind="folder", sha256=_sha256_bytes(index_data), parts=parts,
                     unlisted=unlisted, unsupported=other)


def read_source(path: Path) -> OdxSource:
    """Read a .pdx file or an extracted folder (one that holds index.xml). Read-only."""
    path = Path(path)
    if path.is_dir():
        return _read_folder(path)
    if path.is_file():
        if path.suffix.lower() != PDX_SUFFIX:
            raise PackageError(f"'{path.name}' is not a .pdx file or an extracted folder")
        return _read_pdx(path)
    raise PackageError(f"'{path}' does not exist")


# ---------------------------------------------------------------------------
# Mapping to ADR-015 records
# ---------------------------------------------------------------------------

def ecu_token(raw: str) -> str:
    """ECU id that passes the loader's id rule. Keeps case (container ids such as CATENGINE are already valid).

    Anything else is cleaned and suffixed with a SHA-1 of the raw token, so two tokens cannot collide.
    """
    stem = raw.split(".", 1)[0].upper()
    if model.ID_RE.match(raw) and not raw.endswith(".") and stem not in model.RESERVED_DEVICE_NAMES:
        return raw
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", raw).strip("_.-")[:55] or "id"
    digest = hashlib.sha1(raw.encode("utf-8")).hexdigest()[:8]
    return f"{cleaned}_{digest}"


def genuine_description(text: str | None, display: str, raw_trouble: str | None) -> str | None:
    """TEXT as a description only when it says more than the code. A TEXT that repeats the display code
    (or the numeric trouble code) is not a description."""
    if text is None:
        return None
    value = text.strip()
    if not value or value.upper() == display.strip().upper():
        return None
    if raw_trouble is not None and value == raw_trouble.strip():
        return None
    return value


def family_id(label: str) -> str:
    """Family id from a .pdx file name or an extracted folder name (paccar.pdx, paccar_extracted -> paccar)."""
    name = label
    for suffix in ("_extracted", PDX_SUFFIX):
        if name.lower().endswith(suffix):
            name = name[: -len(suffix)]
    return name


def is_anonymous_family(label: str) -> bool:
    """True when the family id is a numeric vendor id (e.g. 800023000000). Such a family has no family name."""
    return bool(ANONYMOUS_RE.match(family_id(label)))


def _join_names(names: list[str]) -> str:
    shown = names[:LIST_LIMIT]
    more = len(names) - len(shown)
    return ", ".join(shown) + (f" (+{more} more)" if more > 0 else "")


def _hint(sig: tuple) -> str:
    bit_length, base_type, category, coded, physical = sig
    pieces = []
    if bit_length is not None:
        pieces.append(f"bit length {bit_length}")
    if base_type:
        pieces.append(f"coded type {base_type}")
    if category:
        pieces.append(f"category {category}")
    if coded:
        pieces.append(f"coded limits {coded[0] or '-'}..{coded[1] or '-'} (ODX constraint, not a scale)")
    if physical:
        pieces.append(f"physical limits {physical[0] or '-'}..{physical[1] or '-'} (ODX constraint, not a scale)")
    return "ODX " + (", ".join(pieces) if pieces else "has no coded type")


def map_sources(sources: list[OdxSource], *, protocols: list[str], make: str, model_name: str,
                region: str) -> Mapped:
    """Turn ODX sources into ADR-015 records. Pure: no files written, no paths from Reference/ kept."""
    ordered = sorted(sources, key=lambda s: (s.label, s.sha256))

    # 1. Every module keeps its ECU, even when its bytes match another family's module: the ECU belongs to the
    #    family. Identical content is recorded. DTC and PID records are deduplicated below, so nothing is lost.
    first_seen: dict[str, str] = {}
    identical: list[dict] = []
    kept: list[tuple[OdxSource, OdxPart, OdxModule]] = []
    for src in ordered:
        for part in src.parts:
            origin = first_seen.get(part.sha256)
            if origin is None:
                first_seen[part.sha256] = f"{src.label} / {part.file}"
            else:
                identical.append({"source": src.label, "file": part.file, "identical_to": origin})
            for mod in part.modules:
                kept.append((src, part, mod))

    # 2. One ECU per module. A container id shared by several modules is qualified with its family id for every
    #    one of them, so no module is "the" CATENGINE by accident. Any remaining clash gets a counter.
    base_counts = Counter(ecu_token(mod.container_id).lower() for _s, _p, mod in kept)
    used: set[str] = set()
    ecus: list[dict] = []
    module_rows: list[dict] = []
    ecu_ids: list[str] = []
    for src, part, mod in kept:
        family = family_id(src.label)
        anonymous = is_anonymous_family(src.label)
        base = ecu_token(mod.container_id)
        qualified = base_counts[base.lower()] > 1
        eid = ecu_token(f"{family}.{mod.container_id}") if qualified else base
        candidate = eid
        n = 1
        while candidate.lower() in used:
            candidate = ecu_token(f"{eid}.{n}")
            n += 1
        eid = candidate
        used.add(eid.lower())
        ecu_ids.append(eid)

        note = f"ODX {src.label} / {part.file}: DIAG-LAYER-CONTAINER {mod.container_id}; addressing {model.TODO_SPEC}"
        if qualified:
            note += f"; container id shared by several modules, so the id is qualified with family {family}"
        if anonymous:
            note += f"; family id {family} is numeric, so there is no family name"
        if mod.protocol_sdg:
            note += f"; ODX SDG protocol {', '.join(mod.protocol_sdg)} (recorded, not mapped)"
        ecus.append({
            "id": eid,
            "name": mod.name,
            "description": None,
            "request_id": None,
            "response_id": None,
            "target_address": None,
            "source_address": None,
            "protocols": list(protocols),
            "source": note,
        })
        module_rows.append({
            "ecu_id": eid,
            "container_id": mod.container_id,
            "name": mod.name,
            "family": family,
            "anonymous_family": anonymous,
            "id_qualified": qualified,
            "source": src.label,
            "file": part.file,
            "dtcs": len(mod.dtcs),
            "dops": len(mod.dops),
        })

    conflicts: list[str] = []

    # 3. DTCs keyed by display code (case-insensitive, like the validator). Disagreeing values stay null.
    acc: dict[str, dict] = {}
    for _src, _part, mod in kept:
        for d in mod.dtcs:
            key = d.display_code.upper()
            a = acc.setdefault(key, {"display": d.display_code, "numerics": set(), "texts": set(),
                                     "shorts": [], "modules": [], "raw_bad": [], "spellings": set()})
            a["spellings"].add(d.display_code)
            if d.trouble_code is not None:
                a["numerics"].add(d.trouble_code)
            elif d.raw_trouble_code is not None:
                a["raw_bad"].append(d.raw_trouble_code)
            text = genuine_description(d.text, d.display_code, d.raw_trouble_code)
            if text is not None:
                a["texts"].add(text)
            if d.short_name and d.short_name not in a["shorts"]:
                a["shorts"].append(d.short_name)
            if mod.name not in a["modules"]:
                a["modules"].append(mod.name)

    dtcs: list[dict] = []
    numeric_count = 0
    described = 0
    non_integer: list[str] = []
    for key in sorted(acc):
        a = acc[key]
        display = a["display"]
        notes = []
        if len(a["numerics"]) > 1:
            numeric = None
            values = ", ".join(str(v) for v in sorted(a["numerics"]))
            conflicts.append(f"{display}: numeric trouble code differs across modules ({values}); left null")
            notes.append("numeric trouble code conflicts across modules, left null")
        elif a["numerics"]:
            numeric = str(next(iter(a["numerics"])))
        else:
            numeric = None
        for raw in a["raw_bad"]:
            non_integer.append(f"{display}: TROUBLE-CODE '{raw}' is not an integer")
        if len(a["texts"]) > 1:
            description = None
            conflicts.append(f"{display}: ODX TEXT differs across modules; left null")
            notes.append("ODX TEXT conflicts across modules, left null")
        elif a["texts"]:
            description = next(iter(a["texts"]))
            notes.append("description from ODX TEXT")
        else:
            description = None
            notes.append("ODX TEXT repeats the display code, so no description")
        if len(a["spellings"]) > 1:
            notes.append("display code spelled differently across modules: " + ", ".join(sorted(a["spellings"])))
        numeric_count += numeric is not None
        described += description is not None
        dtcs.append({
            "display_code": display,
            "numeric_code": numeric,
            "description": description,
            "system": None,
            "severity": None,
            "spn": None,
            "fmi": None,
            "protocol": None,
            "source": (f"ODX: DTC in {len(a['modules'])} module(s): {_join_names(a['modules'])}; "
                       f"SHORT-NAME {_join_names(a['shorts']) if a['shorts'] else 'none'}; "
                       + "; ".join(notes)
                       + "; numeric trouble code from TROUBLE-CODE; no SPN/FMI, severity or units in ODX"),
        })

    # 4. PIDs: DATA-OBJECT-PROP names, keyed by the lowercase PID id (nexiq.safe_id). Conflicting definitions
    #    drop the hint and are reported; the name is never changed.
    pacc: dict[str, dict] = {}
    for _src, _part, mod in kept:
        for d in mod.dops:
            pid_id = nexiq.safe_id(d.short_name)
            a = pacc.setdefault(pid_id, {"names": [], "sigs": [], "modules": []})
            if d.short_name not in a["names"]:
                a["names"].append(d.short_name)
            sig = d.signature()
            if sig not in a["sigs"]:
                a["sigs"].append(sig)
            if mod.name not in a["modules"]:
                a["modules"].append(mod.name)

    pids: list[dict] = []
    bit_length_count = 0
    for pid_id in sorted(pacc):
        a = pacc[pid_id]
        name = a["names"][0]
        notes = []
        if len(a["names"]) > 1:
            conflicts.append(f"PID {pid_id}: name spelled differently across modules ({', '.join(a['names'])}); first kept")
            notes.append("name spelled differently across modules")
        if len(a["sigs"]) == 1:
            hint = _hint(a["sigs"][0])
            bit_length_count += a["sigs"][0][0] is not None
        else:
            hint = "ODX definitions differ across modules, hint omitted"
            conflicts.append(f"PID {name}: ODX bit length/type/limits differ across modules; hint omitted")
        pids.append({
            "id": pid_id,
            "name": name,
            "description": None,
            "unit": None,
            "scaling_kind": "linear",
            "scale": None,
            "offset": None,
            "enum_values": [],
            "bits": [],
            "source": (f"ODX data object in {len(a['modules'])} module(s): {_join_names(a['modules'])}; "
                       f"{hint}" + ("; " + "; ".join(notes) if notes else "")
                       + f"; units and scaling not in ODX ({model.TODO_SPEC})"),
        })

    vehicles = [{
        "year": None,
        "make": make,
        "model": model_name,
        "region": region,
        "engine": None,
        "ecu_ids": list(ecu_ids),
        "source": (f"ODX {', '.join(s.label for s in ordered)}: component-level entry '{model_name}' covering "
                   f"{len(ecu_ids)} ECU module(s), not an OEM vehicle application; year and engine {model.TODO_SPEC}"),
    }]

    stats = {
        "modules": len(kept),
        "modules_anonymous": sum(1 for row in module_rows if row["anonymous_family"]),
        "identical_module_files": len(identical),
        "dtc_total": len(dtcs),
        "dtc_described": described,
        "dtc_numeric": numeric_count,
        "pid_total": len(pids),
        "pid_units": 0,
        "pid_bit_length": bit_length_count,
        "vehicles": len(vehicles),
    }
    report = {
        "kind": "pdx",
        "sources": [{
            "label": s.label,
            "family": family_id(s.label),
            "kind": s.kind,
            "sha256": s.sha256,
            "module_files": [{"file": p.file, "sha256": p.sha256, "containers": len(p.modules)} for p in s.parts],
            "unlisted_odx_d": s.unlisted,
            "unsupported_index_entries": s.unsupported,
        } for s in ordered],
        "identical_module_files": identical,
        "modules": module_rows,
        "conflicts_left_null": conflicts,
        "non_integer_trouble_codes": non_integer,
        "dtc_without_display_code": sum(m.dtc_without_display for _s, _p, m in kept),
        "dop_without_name": sum(m.dop_without_name for _s, _p, m in kept),
        "stats": stats,
    }
    return Mapped(ecus=ecus, dtcs=dtcs, pids=pids, vehicles=vehicles, report=report, stats=stats,
                  protocols=list(protocols))


def coverage_note(stats: dict, tier: int) -> str:
    return (
        f"Tier {tier}: ODX import (PDX/ODX-D): {stats['modules']} ECU module(s), "
        f"{stats['modules_anonymous']} with anonymous numeric ids and no family name. "
        f"DTCs: {stats['dtc_total']} display codes, {stats['dtc_described']} with a description "
        f"(ODX TEXT repeats the display code), {stats['dtc_numeric']} with a numeric trouble code. "
        f"PIDs: {stats['pid_total']} data objects with names; units and scaling are not in ODX. "
        f"Vehicles: {stats['vehicles']} component-level entry. "
        f"{model.TODO_SPEC}: CAN addressing, request templates, units and scaling, SPN/FMI, procedures, "
        "and vehicle model/year rows."
    )
