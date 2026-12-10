"""ECU addressing and vehicle coverage from opendbc (comma.ai, MIT licence) as package trees (developer-side).

opendbc ships, per brand, the diagnostic CAN addresses openpilot queries for firmware versions
(``opendbc/car/<brand>/fingerprints.py`` FW_VERSIONS, ``values.py`` FW_QUERY_CONFIG) and the supported models
with model years (``CarDocs`` entries in ``values.py``). Those addresses were seen answering on real vehicles,
so they are recorded with confidence ``observed``. This module reads the files as syntax trees: opendbc is never
imported or run (it needs pycapnp, and its code is not ours to execute).

What it gives per brand: ECUs with request/response CAN ids, one topology network per id width, and one
vehicles.json row per make/model/year with the ECUs seen on that platform. What it does not give: DTC text,
PIDs, units, procedures or bit rates, so packages built from it are tier 0 and stay below the OEM packages.

Response ids follow opendbc's ``uds.get_rx_addr_for_tx_addr``: 11-bit request + the query's ``rx_offset``
(default 0x8); 29-bit ids swap the last two bytes. When the queries that cover an ECU disagree on the offset,
the response id is left null (AGENTS.md rule 5). ECUs behind a sub-address (ISO-TP extended addressing) keep
null ids in ecus.json; their ids and sub-address are in topology.json only, so nothing sends a plain request to
a shared id.
"""

from __future__ import annotations

import ast
import re
from collections import defaultdict
from dataclasses import dataclass, field
from pathlib import Path

from . import model, source

LICENCE = "opendbc (comma.ai, MIT licence)"
DEFAULT_RX_OFFSET = 0x8
DEFAULT_BUS = 1
DEFAULT_PRIORITY = 5  # below every OEM package (10+): opendbc fills gaps, it never leads where OEM data exists
FUNCTIONAL_ADDRS = frozenset({0x7DF, 0x18DB33F1})
SKIP_BRANDS = frozenset({"body", "mock"})  # comma body is a robot, not a vehicle

# opendbc spelling -> the spelling GseTechPro.Devices.VinDecoder uses (makes are matched case-insensitively).
MAKE_ALIASES = {"Škoda": "Skoda", "Škoda": "Skoda"}
MAKE_REGIONS = {
    "Acura": "asian", "Audi": "european", "BYD": "asian", "Buick": "domestic", "CUPRA": "european",
    "Cadillac": "domestic", "Chevrolet": "domestic", "Chrysler": "domestic", "Dodge": "domestic",
    "Ford": "domestic", "GMC": "domestic", "Genesis": "asian", "Holden": "domestic", "Honda": "asian",
    "Hyundai": "asian", "Jeep": "domestic", "Kia": "asian", "Lexus": "asian", "Lincoln": "domestic",
    "MAN": "european", "MG": "asian", "Mazda": "asian", "Nissan": "asian", "Peugeot": "european",
    "Porsche": "european", "Ram": "domestic", "Rivian": "domestic", "SEAT": "european", "Skoda": "european",
    "Subaru": "asian", "Tesla": "domestic", "Toyota": "asian", "Volkswagen": "european",
}
ECU_NAMES = {
    "abs": "ABS / brake control module", "adas": "Driver assistance module", "body": "Body control module",
    "combinationMeter": "Instrument cluster", "cornerRadar": "Corner radar", "debug": "Auxiliary module",
    "dsu": "Driving support unit", "electricBrakeBooster": "Electric brake booster", "engine": "Engine control module",
    "epb": "Electric parking brake", "eps": "Electric power steering", "fwdCamera": "Forward camera",
    "fwdRadar": "Forward radar", "gateway": "Gateway", "hud": "Head-up display", "hvac": "Climate control",
    "hybrid": "Hybrid control module", "parkingAdas": "Parking assistance module", "shiftByWire": "Shift-by-wire module",
    "srs": "Airbag (SRS) module", "telematics": "Telematics module", "transmission": "Transmission control module",
    "vsa": "Vehicle stability assist",
}
DOCS_RE = re.compile(r"^(?P<name>.*?\S)\s+(?P<years>\d{4}(?:-\d{2,4})?(?:,\s*\d{4}(?:-\d{2,4})?)*)$")


class OpendbcError(ValueError):
    """The opendbc tree is missing a file or holds something this reader does not understand."""


@dataclass
class _Request:
    whitelist: frozenset[str] | None  # None = applies to every ECU (empty list, or not resolvable)
    rx_offset: int
    bus: int
    resolved: bool = True


@dataclass
class Brand:
    name: str
    requests: list[_Request] = field(default_factory=list)
    extra_ecus: list[tuple[str, int, int | None]] = field(default_factory=list)
    platform_ecus: dict[str, set[tuple[str, int, int | None]]] = field(default_factory=dict)
    platform_docs: dict[str, list[str]] = field(default_factory=dict)
    notes: list[str] = field(default_factory=list)


# --- syntax-tree helpers --------------------------------------------------------------------------------------

def _module_ints(tree: ast.Module) -> dict[str, int]:
    """Module-level ``NAME = <int expression>`` constants (e.g. GM_RX_OFFSET = 0x400)."""
    env: dict[str, int] = {}
    for node in tree.body:
        if isinstance(node, ast.Assign) and len(node.targets) == 1 and isinstance(node.targets[0], ast.Name):
            value = _int(node.value, env)
            if value is not None:
                env[node.targets[0].id] = value
    return env


def _int(node: ast.AST | None, env: dict[str, int]) -> int | None:
    if node is None:
        return None
    if isinstance(node, ast.Constant) and isinstance(node.value, int) and not isinstance(node.value, bool):
        return node.value
    if isinstance(node, ast.Name):
        return env.get(node.id)
    if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.USub, ast.UAdd)):
        inner = _int(node.operand, env)
        return None if inner is None else (-inner if isinstance(node.op, ast.USub) else inner)
    if isinstance(node, ast.BinOp) and isinstance(node.op, (ast.Add, ast.Sub)):
        left, right = _int(node.left, env), _int(node.right, env)
        if left is None or right is None:
            return None
        return left + right if isinstance(node.op, ast.Add) else left - right
    return None


def _call_name(node: ast.Call) -> str:
    func = node.func
    return func.id if isinstance(func, ast.Name) else func.attr if isinstance(func, ast.Attribute) else ""


def _ecu_attr(node: ast.AST) -> str | None:
    """``Ecu.engine`` (or ``CarParams.Ecu.engine``) -> "engine"."""
    if isinstance(node, ast.Attribute):
        base = node.value
        if (isinstance(base, ast.Name) and base.id == "Ecu") or (isinstance(base, ast.Attribute) and base.attr == "Ecu"):
            return node.attr
    return None


def _ecu_key(node: ast.AST, env: dict[str, int]) -> tuple[str, int, int | None] | None:
    """``(Ecu.engine, 0x7e0, None)`` -> ("engine", 0x7e0, None); anything else -> None."""
    if not (isinstance(node, ast.Tuple) and len(node.elts) == 3):
        return None
    ecu = _ecu_attr(node.elts[0])
    addr = _int(node.elts[1], env)
    sub_node = node.elts[2]
    sub = None if isinstance(sub_node, ast.Constant) and sub_node.value is None else _int(sub_node, env)
    if ecu is None or addr is None or (sub is None and not (isinstance(sub_node, ast.Constant) and sub_node.value is None)):
        return None
    return ecu, addr, sub


def _assigned(tree: ast.Module, name: str) -> ast.AST | None:
    for node in tree.body:
        if isinstance(node, ast.Assign) and any(isinstance(t, ast.Name) and t.id == name for t in node.targets):
            return node.value
        if isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.target.id == name:
            return node.value
    return None


def _keyword(call: ast.Call, name: str) -> ast.AST | None:
    return next((k.value for k in call.keywords if k.arg == name), None)


# --- readers --------------------------------------------------------------------------------------------------

def _parse(path: Path) -> ast.Module:
    try:
        return ast.parse(path.read_text(encoding="utf-8"), filename=str(path))
    except (OSError, SyntaxError, UnicodeDecodeError) as exc:
        raise OpendbcError(f"{path}: cannot read ({exc})") from exc


def _read_query_config(tree: ast.Module, env: dict[str, int], brand: Brand) -> None:
    config = _assigned(tree, "FW_QUERY_CONFIG")
    if not isinstance(config, ast.Call):
        brand.notes.append("values.py has no FW_QUERY_CONFIG; response ids use the default offset 0x8")
        return
    requests = _keyword(config, "requests")
    calls: list[ast.Call] = []
    if isinstance(requests, (ast.List, ast.Tuple)):
        for elt in requests.elts:
            calls += [n for n in ast.walk(elt) if isinstance(n, ast.Call) and _call_name(n) == "Request"]
    for call in calls:
        offset_node = _keyword(call, "rx_offset")
        rx_offset = DEFAULT_RX_OFFSET if offset_node is None else _int(offset_node, env)
        bus = _int(_keyword(call, "bus"), env)
        white_node = _keyword(call, "whitelist_ecus")
        whitelist: frozenset[str] | None = None
        resolved = True
        if isinstance(white_node, (ast.List, ast.Tuple)):
            names = [_ecu_attr(e) for e in white_node.elts]
            if names and all(names):
                whitelist = frozenset(n for n in names if n)
            elif names:
                resolved = False
        elif white_node is not None:
            resolved = False  # e.g. a comprehension variable: treat as "any ECU" so a differing offset shows as a conflict
        if rx_offset is None:
            brand.notes.append("a Request has an rx_offset this reader cannot resolve; it is ignored")
            continue
        if not resolved:
            brand.notes.append("a Request whitelist could not be resolved; it is counted for every ECU")
        brand.requests.append(_Request(whitelist, rx_offset, DEFAULT_BUS if bus is None else bus, resolved))
    extra = _keyword(config, "extra_ecus")
    if isinstance(extra, (ast.List, ast.Tuple)):
        for elt in extra.elts:
            key = _ecu_key(elt, env)
            if key:
                brand.extra_ecus.append(key)


def _read_platform_docs(tree: ast.Module, brand: Brand) -> None:
    for node in tree.body:
        if not (isinstance(node, ast.ClassDef) and node.name == "CAR"):
            continue
        for stmt in node.body:
            if not (isinstance(stmt, ast.Assign) and len(stmt.targets) == 1 and isinstance(stmt.targets[0], ast.Name)):
                continue
            docs = [n.args[0].value for n in ast.walk(stmt.value)
                    if isinstance(n, ast.Call) and "CarDocs" in _call_name(n) and n.args
                    and isinstance(n.args[0], ast.Constant) and isinstance(n.args[0].value, str)]
            brand.platform_docs[stmt.targets[0].id] = docs


def _read_fw_versions(tree: ast.Module, env: dict[str, int], brand: Brand) -> None:
    table = _assigned(tree, "FW_VERSIONS")
    if not isinstance(table, ast.Dict):
        brand.notes.append("fingerprints.py has no FW_VERSIONS table")
        return
    for key, value in zip(table.keys, table.values):
        if not (isinstance(key, ast.Attribute) and isinstance(value, ast.Dict)):
            continue
        ecus = brand.platform_ecus.setdefault(key.attr, set())
        for ecu_node in value.keys:
            ecu = _ecu_key(ecu_node, env) if ecu_node is not None else None
            if ecu:
                ecus.add(ecu)


def read_brand(brand_dir: Path) -> Brand:
    values, prints = brand_dir / "values.py", brand_dir / "fingerprints.py"
    if not values.is_file():
        raise OpendbcError(f"{brand_dir}: values.py not found")
    brand = Brand(brand_dir.name)
    values_tree = _parse(values)
    env = _module_ints(values_tree)
    _read_query_config(values_tree, env, brand)
    _read_platform_docs(values_tree, brand)
    if prints.is_file():
        prints_tree = _parse(prints)
        _read_fw_versions(prints_tree, {**env, **_module_ints(prints_tree)}, brand)
    else:
        brand.notes.append("no fingerprints.py: no per-platform ECU list")
    return brand


def car_dir(opendbc_root: Path) -> Path:
    """Accept the repository root, the ``opendbc`` package folder or ``opendbc/car`` itself."""
    for candidate in (opendbc_root / "opendbc" / "car", opendbc_root / "car", opendbc_root):
        if (candidate / "fw_query_definitions.py").is_file():
            return candidate
    raise OpendbcError(f"{opendbc_root}: not an opendbc checkout (no opendbc/car/fw_query_definitions.py)")


def opendbc_version(opendbc_root: Path) -> str | None:
    for candidate in (opendbc_root / "pyproject.toml", opendbc_root.parent / "pyproject.toml",
                      opendbc_root.parent.parent / "pyproject.toml"):
        if candidate.is_file():
            m = re.search(r'^version\s*=\s*"([^"]+)"', candidate.read_text(encoding="utf-8"), re.M)
            if m and model.SEMVER_RE.match(m.group(1)):
                return m.group(1)
    return None


def list_brands(opendbc_root: Path) -> list[str]:
    root = car_dir(opendbc_root)
    return sorted(p.name for p in root.iterdir()
                  if p.is_dir() and (p / "values.py").is_file() and p.name not in SKIP_BRANDS)


# --- mapping --------------------------------------------------------------------------------------------------

def rx_addr(tx: int, rx_offset: int) -> int | None:
    """opendbc ``uds.get_rx_addr_for_tx_addr``; None for functional or out-of-range ids."""
    if tx in FUNCTIONAL_ADDRS:
        return None
    if tx < 0xFFF8:
        return tx + rx_offset
    if 0x10000000 < tx < 0xFFFFFFFF:
        return (tx & 0xFFFF0000) + (tx << 8 & 0xFF00) + (tx >> 8 & 0xFF)
    return None


def ecu_id(ecu: str, addr: int, sub: int | None) -> str:
    return f"{ecu}-{addr:x}" if sub is None else f"{ecu}-{addr:x}-{sub:x}"


def parse_docs_name(text: str) -> tuple[str, str, list[int]] | None:
    """"Toyota RAV4 Hybrid 2019-21" -> ("Toyota", "RAV4 Hybrid", [2019, 2020, 2021]); None if it has no years."""
    m = DOCS_RE.match(text.strip())
    if not m:
        return None
    words = m.group("name").split()
    if len(words) < 2:
        return None
    make = MAKE_ALIASES.get(words[0], words[0])
    years: set[int] = set()
    for part in re.split(r",\s*", m.group("years")):
        lo, _, hi = part.partition("-")
        start = int(lo)
        end = start if not hi else int(hi) if len(hi) == 4 else (start // 100) * 100 + int(hi)
        if end < start or end - start > 40:
            return None
        years.update(range(start, end + 1))
    return make, " ".join(words[1:]), sorted(years)


def _offsets_for(brand: Brand, ecu: str) -> set[int]:
    return {r.rx_offset for r in brand.requests if r.whitelist is None or ecu in r.whitelist}


def build_tree(brand: Brand, out: Path, *, version: str, priority: int = DEFAULT_PRIORITY,
               source_label: str = "opendbc") -> dict:
    """Write one package tree for a brand. Returns a report (counts, conflicts, errors)."""
    report: dict = {"brand": brand.name, "errors": [], "conflicts": [], "notes": list(brand.notes), "skipped_docs": []}
    all_keys: set[tuple[str, int, int | None]] = set(brand.extra_ecus)
    for keys in brand.platform_ecus.values():
        all_keys |= keys
    all_keys = {k for k in all_keys if k[1] not in FUNCTIONAL_ADDRS}

    ecus, nodes = [], {False: [], True: []}
    for ecu, addr, sub in sorted(all_keys, key=lambda k: (k[1], k[2] if k[2] is not None else -1, k[0])):
        eid = ecu_id(ecu, addr, sub)
        if not model.ID_RE.match(eid):
            report["errors"].append(f"ECU id '{eid}' is not a valid id")
            continue
        extended = addr > 0x7FF
        offsets = _offsets_for(brand, ecu)
        if not offsets:
            offsets = {DEFAULT_RX_OFFSET}
            offset_note = "no FW query covers this ECU; default offset 0x8"
        else:
            offset_note = "rx_offset " + ", ".join(hex(o) for o in sorted(offsets))
        response = rx_addr(addr, next(iter(offsets))) if len(offsets) == 1 or extended else None
        if response is None and not extended:
            report["conflicts"].append(f"{eid}: FW queries use offsets {sorted(hex(o) for o in offsets)}; response id left null")
        seen_on = sorted(p for p, keys in brand.platform_ecus.items() if (ecu, addr, sub) in keys)
        where = (f"FW_VERSIONS on {len(seen_on)} platform(s)" if seen_on else "FW_QUERY_CONFIG extra_ecus")
        cite = f"{LICENCE} {source_label}/{brand.name}: {where}; request {addr:#x}"
        cite += f", sub-address {sub:#x}" if sub is not None else ""
        cite += f"; response {'swapped 29-bit id' if extended else offset_note}"
        name = ECU_NAMES.get(ecu, ecu)
        ecus.append({
            "id": eid,
            "name": name,
            "description": (f"{name} (opendbc Ecu.{ecu})"
                            + (f"; behind sub-address {sub:#x} on {addr:#x} (ISO-TP extended addressing), so the "
                               "CAN ids are in topology.json only" if sub is not None else "")),
            "request_id": None if sub is not None else addr,
            "response_id": None if sub is not None else response,
            "is_extended": extended,
            "target_address": None,
            "source_address": None,
            "protocols": [],
            "source": cite,
        })
        nodes[extended].append({
            "ecu_id": eid, "request_id": addr, "response_id": response,
            "diag_address": sub, "confidence": None, "source": cite,
        })

    networks = []
    for extended, label in ((False, "11-bit"), (True, "29-bit")):
        if not nodes[extended]:
            continue
        networks.append({
            "id": f"opendbc-diag-{'29' if extended else '11'}bit",
            "name": f"Diagnostic CAN, {label} ids (opendbc firmware queries)",
            "kind": "can",
            "transport": "ISO15765",
            "bitrate": None,
            "is_extended": extended,
            "functional_request_id": 0x18DB33F1 if extended else 0x7DF,
            "gateway_ecu_id": None,
            "platforms": [],
            "nodes": nodes[extended],
            "confidence": "observed",
            "source": f"{LICENCE} {source_label}/{brand.name}/values.py FW_QUERY_CONFIG and fingerprints.py FW_VERSIONS; "
                      "bus and bit rate are not stated",
        })

    known_ids = {e["id"] for e in ecus}
    vehicles: dict[tuple[int, str, str], dict] = {}
    makes: set[str] = set()
    for platform, docs in sorted(brand.platform_docs.items()):
        platform_ids = sorted(ecu_id(*k) for k in brand.platform_ecus.get(platform, set()) if ecu_id(*k) in known_ids)
        for text in docs:
            parsed = parse_docs_name(text)
            if parsed is None:
                report["skipped_docs"].append(text)
                continue
            make, model_name, years = parsed
            region = MAKE_REGIONS.get(make)
            if region is None:
                report["errors"].append(f"{platform}: make '{make}' has no region in MAKE_REGIONS ('{text}')")
                continue
            makes.add(make)
            for year in years:
                key = (year, make.lower(), model_name.lower())
                row = vehicles.get(key)
                if row is None:
                    vehicles[key] = {
                        "year": year, "make": make, "model": model_name, "region": region, "engine": None,
                        "ecu_ids": platform_ids,
                        "source": f"{LICENCE} {source_label}/{brand.name}/values.py CAR.{platform} '{text}'",
                    }
                else:
                    row["ecu_ids"] = sorted(set(row["ecu_ids"]) | set(platform_ids))

    if not makes:
        report["errors"].append("no supported vehicles with a make and model years")
        return report
    regions = sorted({MAKE_REGIONS[m] for m in makes})
    title = brand.name.upper() if len(brand.name) <= 3 else brand.name.capitalize()
    package_id = f"opendbc-{brand.name}"
    manifest = source.build_manifest(
        package_id=package_id, name=f"opendbc {title}: ECU addressing and vehicle coverage", version=version,
        tier=0, make=sorted(makes)[0], region=regions[0], priority=priority, protocols=[],
        source=f"{LICENCE}, {source_label}/{brand.name} (values.py, fingerprints.py)",
        coverage_note=(f"Tier 0: no DTC text or PIDs. {len(ecus)} ECUs with diagnostic CAN request ids "
                       f"observed by openpilot ({sum(1 for e in ecus if e['response_id'] is not None)} with a "
                       f"response id), {len(vehicles)} vehicle model/year rows. Bus and bit rate are not stated. "
                       f"{model.TODO_SPEC}: DTC text, PIDs, procedures."),
    )
    manifest["match"]["makes"] = sorted(makes)
    manifest["match"]["regions"] = regions
    extended_sections = {"topology.json": networks}
    source.apply_extended_manifest(manifest, extended_sections)
    source.write_tree(out, manifest=manifest, ecus=ecus, dtcs=[], pids=[], services=[],
                      vehicles=sorted(vehicles.values(), key=lambda v: (v["make"], v["model"], v["year"])),
                      extended=extended_sections)
    report.update(package_id=package_id, makes=sorted(makes), ecus=len(ecus),
                  ecus_with_response=sum(1 for e in ecus if e["response_id"] is not None),
                  sub_addressed=sum(1 for e in ecus if e["request_id"] is None), vehicles=len(vehicles),
                  networks=len(networks))
    return report


def import_opendbc(opendbc_root: Path, out_root: Path, *, brands: list[str] | None = None, version: str | None = None,
                   priority: int = DEFAULT_PRIORITY) -> list[dict]:
    """Write ``out_root/opendbc-<brand>`` for every (or each named) brand. Returns one report per brand."""
    root = car_dir(opendbc_root)
    version = version or opendbc_version(opendbc_root) or "0.0.0"
    if not model.SEMVER_RE.match(version):
        raise OpendbcError(f"version '{version}' is not semantic (x.y.z)")
    wanted = brands or list_brands(opendbc_root)
    reports = []
    for name in wanted:
        brand_dir = root / name
        if name in SKIP_BRANDS or not (brand_dir / "values.py").is_file():
            reports.append({"brand": name, "errors": [f"no opendbc brand '{name}'"]})
            continue
        reports.append(build_tree(read_brand(brand_dir), out_root / f"opendbc-{name}", version=version, priority=priority))
    return reports
