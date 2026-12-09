"""Merge vendor service-tool extractions (the ``*-odx`` outputs) into existing OEM package trees.

Read side only, additive. Each adapter turns one extraction into normalized rows; ``merge_into_tree``
adds them to a package source tree, builds the ``.gseoem`` and validates it.

Rules (same as the Cummins INSITE merge, ``insite.py``):

* existing package rows win: a DTC that already has text keeps it; only empty fields are filled;
* every added row names its source (tool, table/file, manual page where the extraction records one);
* one display code with different meanings in different modules gets one row listing each meaning;
* J1939 faults are also keyed ``SPN s FMI f`` and J1587 faults ``MID m PID|SID p FMI f`` (``DtcCodes``),
  so a fault read from the vehicle finds its text;
* PID scale/offset only where the source states them (or a plain linear equation does); never guessed;
* CAN ids only where the extraction states them; coding, actuator, reset and write content stays out.

Run from ``tools/oem-packager``::

    python -m oem_packager.vendor_tools --root <E-tech>/output --only isuzu,hino --out out/vendor-tools
"""

from __future__ import annotations

import argparse
import glob
import hashlib
import json
import os
import re
import shutil
from collections import defaultdict
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Iterable

from . import model
from .package import build_package, json_bytes, validate_path
from .source import compute_tier

NL = "\n"
MAX_LABELS = 6
MAX_MEANINGS = 12
MAX_JSON_BYTES = 64 * 1024 * 1024

PROTOCOL_TOKENS = {
    "j1939": "j1939", "sae j1939": "j1939", "can 29-bit": "j1939",
    "j1708": "j1708", "j1587": "j1708", "j1587/j1708": "j1708", "sae j1708 / j1587": "j1708",
    "iso15765": "uds", "iso15765_ps": "uds", "uds": "uds", "iso14229": "uds",
    "kwp2000": "manufacturer", "iso14230": "manufacturer", "kwp81": "manufacturer",
    "j1850vpw": "manufacturer", "j1850pwm": "manufacturer", "obd2": "obd2", "obdii": "obd2",
}


def _clean(text: Any) -> str | None:
    if not isinstance(text, str):
        return None
    text = re.sub(r"\s+", " ", text).strip()
    return text or None


def _int(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    if isinstance(value, int):
        return value
    try:
        s = str(value).strip()
        return int(s, 16) if s.lower().startswith("0x") else int(s)
    except (TypeError, ValueError):
        return None


def _num(value: Any) -> float | None:
    if isinstance(value, bool) or value is None:
        return None
    try:
        f = float(value)
    except (TypeError, ValueError):
        return None
    return f if f == f and abs(f) != float("inf") else None


def _protocol(token: Any) -> str | None:
    return PROTOCOL_TOKENS.get(str(token or "").strip().lower())


def _safe_id(text: str, limit: int = 48) -> str:
    s = re.sub(r"[^A-Za-z0-9._-]+", "_", text).strip("._-")
    s = s[:limit].strip("._-")
    if not s or not s[0].isalnum():
        s = "x" + s
    return s


def j1939_code(spn: Any, fmi: Any) -> str | None:
    s, f = _int(spn), _int(fmi)
    if s is None or f is None or not 0 <= s <= 524287 or not 0 <= f <= 31:
        return None
    return f"SPN {s} FMI {f}"


def j1587_code(mid: Any, pid: Any, sid: Any, fmi: Any) -> str | None:
    m, p, s, f = _int(mid), _int(pid), _int(sid), _int(fmi)
    if m is None or f is None or not 0 <= m <= 255 or not 0 <= f <= 15:
        return None
    if p is not None and p >= 0:
        return f"MID {m} PID {p} FMI {f}"
    if s is not None and s >= 0:
        return f"MID {m} SID {s} FMI {f}"
    return None


# Normalized rows ------------------------------------------------------------------------------

@dataclass
class Dtc:
    code: str
    text: str | None
    source: str
    label: str | None = None          # module / family the meaning belongs to
    spn: int | None = None
    fmi: int | None = None
    numeric: str | None = None
    protocol: str | None = None
    severity: str | None = None
    title: str | None = None          # short meaning used to group; defaults to text


@dataclass
class Pid:
    name: str
    source: str
    description: str | None = None
    unit: str | None = None
    scale: float | None = None
    offset: float | None = None
    scaling_kind: str = "linear"
    enum_values: list = field(default_factory=list)
    ecu_key: str | None = None
    extra: dict = field(default_factory=dict)   # service / identifier / bit fields


@dataclass
class Ecu:
    key: str
    name: str
    source: str
    request_id: int | None = None
    response_id: int | None = None
    source_address: int | None = None
    protocols: list = field(default_factory=list)
    description: str | None = None


@dataclass
class Vehicle:
    make: str
    model: str
    source: str
    year: int | None = None
    engine: str | None = None
    ecu_keys: list = field(default_factory=list)


@dataclass
class Extraction:
    tool: str
    dtcs: list = field(default_factory=list)
    pids: list = field(default_factory=list)
    ecus: list = field(default_factory=list)
    vehicles: list = field(default_factory=list)
    notes: list = field(default_factory=list)


# Linear-equation parsing (IDSS) ---------------------------------------------------------------

_NUM = r"(-?\d+(?:\.\d+)?)"
_EQ = [
    (re.compile(rf"^x$", re.I), lambda m: (1.0, 0.0)),
    (re.compile(rf"^x\*{_NUM}$", re.I), lambda m: (float(m[1]), 0.0)),
    (re.compile(rf"^x/{_NUM}$", re.I), lambda m: (1 / float(m[1]) if float(m[1]) else None, 0.0)),
    (re.compile(rf"^x\*{_NUM}([+-]){_NUM}$", re.I),
     lambda m: (float(m[1]), float(m[3]) * (1 if m[2] == "+" else -1))),
    (re.compile(rf"^x/{_NUM}([+-]){_NUM}$", re.I),
     lambda m: (1 / float(m[1]) if float(m[1]) else None, float(m[3]) * (1 if m[2] == "+" else -1))),
    (re.compile(rf"^x([+-]){_NUM}$", re.I), lambda m: (1.0, float(m[2]) * (1 if m[1] == "+" else -1))),
    (re.compile(rf"^\(x\*{_NUM}\)/{_NUM}$", re.I),
     lambda m: (float(m[1]) / float(m[2]) if float(m[2]) else None, 0.0)),
]


def parse_linear(equation: Any) -> tuple[float, float] | None:
    eq = re.sub(r"\s+", "", str(equation or ""))
    for pat, fn in _EQ:
        m = pat.match(eq)
        if m:
            scale, offset = fn(m)
            if scale is None:
                return None
            return scale, offset
    return None


# Adapters -------------------------------------------------------------------------------------

def _load(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))


def adapt_idss(root: Path) -> Extraction:
    """Isuzu IDSS II: per-module databases (DTC text, parameters with equations, CAN request ids)."""
    ex = Extraction("Isuzu IDSS II")
    base = root / "idss-odx"
    for f in sorted((base / "ecus").glob("*.json")):
        e = _load(f)
        key = e["id"]
        proto = _protocol(e.get("protocol"))
        req, resp = _int(e.get("request_id")), _int(e.get("response_id"))
        # Only CAN (ISO 15765) request/response ids are CAN ids; J1850/KWP header bytes are not.
        can = (e.get("protocol") or "").upper().startswith("ISO15765")
        ex.ecus.append(Ecu(key=key, name=_clean(e.get("name")) or key,
                           source=f"Isuzu IDSS II module database {e.get('file')}",
                           request_id=req if can and req is not None and 0 <= req <= 0x1FFFFFFF else None,
                           response_id=resp if can and resp is not None and 0 <= resp <= 0x1FFFFFFF else None,
                           protocols=[proto] if proto else [],
                           description=f"IDSS module {key} ({e.get('protocol')})"))
        for d in e.get("dtcs") or []:
            code = _clean(d.get("code"))
            if not code or d.get("visible") is False:
                continue
            ex.dtcs.append(Dtc(code=code, text=_clean(d.get("description")), label=key,
                               numeric=str(d["numeric"]) if d.get("numeric") is not None else None,
                               source=f"Isuzu IDSS II {e.get('file')} DTC table"))
        for p in e.get("parameters") or []:
            name = _clean(p.get("name"))
            if not name or p.get("visible") is False:
                continue
            lin = parse_linear(p.get("equation"))
            unit = _clean(p.get("unit"))
            if unit in ("-", "--"):
                unit = None
            # Single-value states only; a range state (value_low != value_high) is not an enumeration.
            states = [x for x in p.get("enum") or [] if isinstance(x, dict)]
            enum = [{"value": _int(x.get("value_low")), "name": str(x.get("long") or x.get("label") or x.get("value_low"))}
                    for x in states if _int(x.get("value_low")) is not None and x.get("value_low") == x.get("value_high")]
            if len(enum) != len(states):
                enum = []
            ex.pids.append(Pid(
                name=name, unit=unit, ecu_key=key,
                description=_clean(p.get("description")) if _clean(p.get("description")) != name else None,
                scale=lin[0] if lin and not enum else None, offset=lin[1] if lin and not enum else None,
                scaling_kind="enumeration" if enum else "linear", enum_values=enum,
                source=f"Isuzu IDSS II {e.get('file')} parameter {p.get('object_id')}"
                       + (f" (equation {p.get('equation')})" if p.get("equation") else "")))
    for v in _load(base / "dataset.json").get("vehicles", []):
        if v.get("make") != "Isuzu" or not _clean(v.get("model")):
            continue
        ex.vehicles.append(Vehicle(make="Isuzu", model=_clean(v["model"]), year=_int(v.get("year")),
                                   engine=_clean(v.get("engine")),
                                   source=f"Isuzu IDSS II VehSel.mdb vehicle {v.get('vehicle_number')}"))
    return ex


def adapt_hino(root: Path) -> Extraction:
    """HinoDX2: DTC groups (English names) and PID signals with stated LSB/offset/unit."""
    ex = Extraction("HinoDX2")
    h = _load(root / "hino-odx" / "dataset.json")
    labels: dict[int, set[str]] = defaultdict(set)
    pid_labels: dict[int, set[str]] = defaultdict(set)
    for v in h.get("variants", []):
        label = " ".join(x for x in (_clean(v.get("name")), _clean(v.get("unit_name"))) if x)
        if v.get("dtc_group_id") is not None:
            labels[v["dtc_group_id"]].add(label)
        if v.get("pid_group_id") is not None:
            pid_labels[v["pid_group_id"]].add(label)
    for gid, g in h.get("dtc_groups", {}).items():
        lab = ", ".join(sorted(labels.get(int(gid), set()))[:3]) or g.get("name")
        for d in g.get("dtcs", []):
            code = _clean(d.get("display_code") or d.get("code"))
            if not code:
                continue
            text = _clean(d.get("name"))
            expl = _clean(d.get("explanation"))
            if expl and expl != text:
                text = f"{text}. {expl}" if text else expl
            ex.dtcs.append(Dtc(code=code, text=text, label=lab,
                               numeric=str(d["trouble_code"]) if d.get("trouble_code") is not None else None,
                               source=f"HinoDX2 TM_VEHICLE_DTC_LIST group {g.get('name')}"))
    for gid, g in h.get("pid_groups", {}).items():
        lab = ", ".join(sorted(pid_labels.get(int(gid), set()))[:3]) or g.get("name")
        for block in g.get("blocks", []):
            for s in block.get("signals", []):
                name = _clean(s.get("name"))
                if not name:
                    continue
                unit = (s.get("unit") or {}).get("name")
                # conv_method 1 and 4 are value = raw * LSB + offset; 3 is text, 8 is a reciprocal and
                # 0/5 carry no factor, so those get no scale.
                linear = s.get("conv_method") in (1, 4) and _num(s.get("lsb"))
                lsb, off = (_num(s.get("lsb")), _num(s.get("offset")) or 0.0) if linear else (None, None)
                enum = [{"value": int(v), "name": str(x.get("text") or x.get("value"))}
                        for x in s.get("pattern") or [] if isinstance(x, dict)
                        for v in [_num(x.get("value"))] if v is not None and v == int(v)]
                extra = {"bit_length": s["size"]} if isinstance(s.get("size"), int) and 1 <= s["size"] <= 64 else {}
                ex.pids.append(Pid(
                    name=name, unit=_clean(unit) if not enum else None, description=f"{lab}: {name}" if lab else None,
                    scale=lsb if not enum else None, offset=off if not enum else None, extra=extra,
                    scaling_kind="enumeration" if enum else "linear", enum_values=enum,
                    source=f"HinoDX2 TM_COM_SIGNAL_LIST {g.get('name')} PID block {block.get('pid_no')}"))
    return ex


def adapt_servicemaxx(root: Path) -> Extraction:
    """Navistar ServiceMaxx: J1939/J1587/KWP fault catalogue and per-engine live data with scaling."""
    ex = Extraction("Navistar ServiceMaxx")
    base = root / "servicemaxx-odx"
    ds = _load(base / "dataset.json")
    for d in ds.get("dtcs", []):
        text = _clean(d.get("description"))
        extra = [x for x in (_clean(d.get("cause")) and f"Cause: {_clean(d.get('cause'))}",
                             _clean(d.get("comment"))) if x]
        if extra:
            text = " ".join([text or ""] + extra).strip()
        src = f"Navistar ServiceMaxx {d.get('source')}"
        proto = (d.get("protocol") or "").upper()
        if proto == "J1708":
            code = j1587_code(d.get("mid"), d.get("pid"), d.get("sid"), d.get("fmi"))
        else:
            code = _clean(d.get("display_trouble_code") or d.get("code"))
        if code:
            ex.dtcs.append(Dtc(code=code, text=text, source=src, label=proto or None,
                               spn=_int(d.get("spn")), fmi=_int(d.get("fmi")),
                               numeric=str(d["trouble_code"]) if d.get("trouble_code") is not None else None,
                               protocol=_protocol(proto)))
        spn_key = j1939_code(d.get("spn"), d.get("fmi"))
        if spn_key and proto in ("J1939", "ISO15765"):
            ex.dtcs.append(Dtc(code=spn_key, text=text, source=src, label=code,
                               spn=_int(d.get("spn")), fmi=_int(d.get("fmi")), protocol="j1939"))
    live = _load(base / "live_data.json")
    for s in live if isinstance(live, list) else []:
        name = _clean(s.get("name"))
        if not name:
            continue
        enum = [{"value": _int(x.get("value")), "name": str(x.get("name") or x.get("label") or x.get("value"))}
                for x in s.get("enum") or [] if isinstance(x, dict) and _int(x.get("value")) is not None]
        extra = {}
        if _int(s.get("bit_length")) and 1 <= _int(s.get("bit_length")) <= 64:
            extra["bit_length"] = _int(s.get("bit_length"))
        ex.pids.append(Pid(
            name=name, unit=_clean(s.get("unit")), description=_clean(s.get("description")),
            scale=_num(s.get("resolution")) if not enum else None, offset=_num(s.get("offset")) if not enum else None,
            scaling_kind="enumeration" if enum else "linear", enum_values=enum, extra=extra,
            source=f"Navistar ServiceMaxx {s.get('evidence') or 'live data'} ({s.get('group') or s.get('protocol')})"))
    for e in ds.get("engines", []):
        if _clean(e.get("description")):
            ex.vehicles.append(Vehicle(make="International", model=_clean(e["description"]),
                                       engine=_clean(e.get("name")),
                                       source=f"Navistar ServiceMaxx ENGINES {e.get('id')}; engine application, "
                                              "not a verified chassis fitment"))
    return ex


def adapt_navistar_md(root: Path) -> Extraction:
    """Navistar MasterDiagnostics 32 (3BX/DLC/DLCII): flash-code text and J1587 live-data scaling."""
    ex = Extraction("Navistar MasterDiagnostics 32")
    ds = _load(root / "navistar-md-odx" / "dataset.json")
    for fam in ds.get("families", []):
        fid = fam.get("id")
        for d in fam.get("dtcs", []):
            code = _int(d.get("code"))
            if code is None:
                continue
            parts = [_clean(d.get("doc_description") or d.get("description"))]
            if _clean(d.get("condition")):
                parts.append(f"Condition: {_clean(d['condition'])}.")
            if _clean(d.get("ata_code")):
                parts.append(f"ATA code {_clean(d['ata_code'])}.")
            ex.dtcs.append(Dtc(code=f"Navistar flash code {code}", text=" ".join(p for p in parts if p) or None,
                               label=f"{fid} ({fam.get('name')})", numeric=str(code),
                               source=f"Navistar MasterDiagnostics {d.get('source')} ({fid})"))
        for s in fam.get("live", []):
            name = _clean(s.get("name"))
            if not name:
                continue
            extra = {}
            if _int(s.get("bit_length")) and 1 <= _int(s.get("bit_length")) <= 64:
                extra["bit_length"] = _int(s["bit_length"])
            if isinstance(s.get("signed"), bool):
                extra["is_signed"] = s["signed"]
            numeric = s.get("kind") == "numeric"
            ex.pids.append(Pid(
                name=name, unit=_clean(s.get("unit")) if numeric else None,
                description=f"{fid} J1587 PID {s.get('pid')}" + (f" ({s.get('acronym')})" if s.get("acronym") else ""),
                scale=_num(s.get("factor")) if numeric else None, offset=_num(s.get("offset")) if numeric else None,
                extra=extra, source=f"Navistar MasterDiagnostics {s.get('source')} ({fid})"))
    return ex


def adapt_serviceranger(root: Path) -> Extraction:
    """Eaton ServiceRanger 3: flash codes joined to J1939 SPN/FMI and J1587/J1939 live data."""
    ex = Extraction("Eaton ServiceRanger 3")
    ds = _load(root / "serviceranger3-odx" / "dataset.json")
    for d in ds.get("dtcs", []):
        desc = _clean(d.get("description"))
        if desc:
            desc = desc.replace("_", " ")
        spn_name = _clean(d.get("spn")) if d.get("spn") not in (None, "Invalid SPN") else None
        group = _clean(d.get("product_group"))
        fmis = [f for f in d.get("fmi") or [] if _int(f) is not None]
        fmi_text = d.get("fmi_text") or []
        base = desc or spn_name
        src = "Eaton ServiceRanger 3 catalogue (Eaton.ServiceRanger.DataBase.Data.Content.dat)"
        if d.get("flash_code"):
            lines = [f"Eaton fault code {d['flash_code']}: {base}." if base else f"Eaton fault code {d['flash_code']}."]
            if spn_name and spn_name != base:
                lines.append(f"SPN: {spn_name}.")
            if fmis:
                lines.append("FMIs: " + "; ".join(
                    f"{f} {fmi_text[i]}" if i < len(fmi_text) and fmi_text[i] else str(f) for i, f in enumerate(fmis)) + ".")
            ex.dtcs.append(Dtc(code=f"Eaton FC {d['flash_code']}", text=" ".join(lines), label=group, source=src))
        spn = _int(d.get("fault_id"))
        if spn and spn_name:
            for i, f in enumerate(fmis):
                key = j1939_code(spn, f)
                if key:
                    ft = fmi_text[i] if i < len(fmi_text) else None
                    text = f"{base}" + (f" - {ft}" if ft else "") + (f" (Eaton fault code {d['flash_code']})" if d.get("flash_code") else "")
                    ex.dtcs.append(Dtc(code=key, text=text, label=group, spn=spn, fmi=_int(f), protocol="j1939",
                                       source=src))
    for p in ds.get("live_data", []):
        defn = p.get("definition") or {}
        name = _clean(defn.get("name"))
        if not name:
            continue
        ex.pids.append(Pid(name=name, unit=_clean(defn.get("unit")), scale=_num(defn.get("factor")),
                           offset=_num(defn.get("offset")),
                           description=f"{p.get('protocol')} {defn.get('kind')} {defn.get('id')} from {p.get('address_name') or p.get('address')}",
                           source=f"Eaton ServiceRanger 3 data monitor ({p.get('protocol')} {defn.get('kind')} {defn.get('id')})"))
    return ex


def adapt_paccar(root: Path) -> Extraction:
    """PACCAR VPD (Kenworth/Peterbilt body electronics): SPN/FMI DTC text, ECU CAN addressing, parameter names."""
    ex = Extraction("PACCAR VPD")
    for f in sorted((root / "paccar-vpd" / "ecus").glob("*.json")):
        e = _load(f)
        key = e["id"]
        a = e.get("addressing") or {}
        req, resp = _int(a.get("request_can_id")), _int(a.get("response_can_id"))
        sa = _int(a.get("source_address"))
        ex.ecus.append(Ecu(key=key, name=_clean(e.get("family_label")) or key,
                           source=f"PACCAR VPD {f.name}; addressing evidence {a.get('evidence') or 'not recorded'}",
                           request_id=req, response_id=resp,
                           source_address=sa if sa is not None and 0 <= sa <= 255 else None,
                           protocols=[p for p in [_protocol(a.get("protocol"))] if p],
                           description=_clean(e.get("description"))))
        label = _clean(e.get("family_label")) or key
        for d in e.get("dtcs") or []:
            title, detail = _clean(d.get("brief") or d.get("title")), _clean(d.get("detail"))
            text = title if not detail or detail == title else f"{title}. {detail}"
            src = f"PACCAR VPD {f.name} DTC {d.get('code_text') or d.get('code')}"
            key_code = j1939_code(d.get("spn"), d.get("fmi"))
            if key_code:
                ex.dtcs.append(Dtc(code=key_code, text=text, label=label, spn=_int(d.get("spn")),
                                   fmi=_int(d.get("fmi")), numeric=_clean(str(d.get("code_text") or "")), protocol="j1939",
                                   source=src))
        for c in e.get("components") or []:
            if c.get("kind") not in ("parameter", "gauge"):
                continue
            name = _clean(c.get("name"))
            if not name:
                continue
            unit = (c.get("unit") or {}).get("name")
            ex.pids.append(Pid(name=name, unit=_clean(unit), ecu_key=key,
                               description=f"{label} {c.get('kind')}" + (f" ({c.get('group_name')})" if c.get("group_name") else ""),
                               source=f"PACCAR VPD {f.name} component {c.get('id')}; read via memory/IO service, "
                                      "request template not included"))
    return ex


def adapt_bendix(root: Path) -> Extraction:
    """Bendix ACom: per-controller J1587 SID/FMI fault text."""
    ex = Extraction("Bendix ACom")
    data = _load(root / "bendix-odx" / "bendix_data.json")
    for d in data.get("dtcs", []):
        sid, fmi = _int(d.get("sid")), _int(d.get("fmi"))
        text = _clean(d.get("description"))
        info = _clean(d.get("information"))
        if info and info != text:
            text = f"{text}. {info}" if text else info
        if sid is None or fmi is None:
            continue
        ex.dtcs.append(Dtc(code=f"Bendix SID {sid} FMI {fmi}", text=text, label=_clean(d.get("ecu")),
                           numeric=_clean(d.get("code")),
                           source=f"Bendix ACom {d.get('source_file')} [{d.get('section')}]"))
    return ex


def adapt_allison_doc(root: Path) -> Extraction:
    """Allison DOC: DTC text from the Allison troubleshooting manuals (cited by manual and page)."""
    ex = Extraction("Allison DOC")
    ds = _load(root / "allison-doc" / "dataset.json")
    for family, rows in (ds.get("dtcs") or {}).items():
        for d in rows:
            code = _clean(d.get("display_code") or d.get("code"))
            if not code:
                continue
            doc = d.get("documentation") or {}
            parts = [_clean(d.get("description"))]
            for k, label in (("circuit_description", "Circuit description"), ("conditions_for_setting", "Conditions for setting"),
                             ("action_taken", "Action taken"), ("conditions_for_clearing", "Conditions for clearing")):
                if _clean(doc.get(k)):
                    parts.append(f"{label}: {_clean(doc[k])}")
            lamp = [x for x in (d.get("check_trans") and f"CHECK TRANS {d['check_trans']}",) if x]
            if lamp:
                parts.append(f"{lamp[0]}.")
            page = f", page {d.get('manual_page')}" if d.get("manual_page") else ""
            ex.dtcs.append(Dtc(code=code, text=(NL + NL).join(p for p in parts if p) or None, label=family,
                               title=_clean(d.get("description")),
                               spn=_int(d.get("spn")), fmi=_int(d.get("fmi")),
                               numeric=str(d["numeric_code"]) if d.get("numeric_code") is not None else None,
                               protocol=d.get("protocol") if d.get("protocol") in model.PROTOCOLS else None,
                               source=f"Allison troubleshooting manual {d.get('manual')}{page} (via Allison DOC)"))
    for p in ds.get("live_data", []):
        name = _clean(p.get("name"))
        if name:
            ex.pids.append(Pid(name=name, unit=_clean(p.get("unit")), description=f"{p.get('family')}: {name}",
                               source=f"Allison DOC {p.get('source')}"))
    return ex


CAT_SOURCE = "catengine.info Caterpillar fault-code cross-reference (Cat ET 2019C extraction)"
CAT_MIDS = {"036": "MID 036 engine ECM", "094": "MID 094 control module"}
_EMBEDDED_CODE = re.compile(r"\b\d{1,4}-\d{1,2}\b")


def _cat_rows(rows: list[dict]) -> tuple[list[dict], list[dict]]:
    """Split clean rows from rows whose text interleaves several table columns.

    The cross-reference is a PDF table (J1939 code | description | CDL code | description | comment).
    A few rows lost their column breaks, so one description carries other codes' text, e.g.
    ``"... : Voltage 94-4 Engine Fuel Below Normal Delivery Pressure ..."``. Every code in those rows
    also has its own clean row, so the tangled rows are dropped.
    """
    clean, tangled = [], []
    for r in rows:
        text = f"{r.get('cid_description') or ''} {r.get('spn_description') or ''}"
        (tangled if _EMBEDDED_CODE.search(text) else clean).append(r)
    return clean, tangled


def _cat_comment(proc: str | None) -> str | None:
    proc = _clean(proc)
    if not proc:
        return None
    proc = re.sub(r"\u201d(?=\w)", "\u201d ", proc)  # "Test\u201dfor" -> "Test\u201d for"
    return f"Procedure: {proc}." if proc.startswith("Troubleshooting") else proc


def adapt_cat(root: Path) -> Extraction:
    """Cat ET: CID-FMI and SPN-FMI cross-reference with the named troubleshooting test."""
    ex = Extraction("Cat ET")
    rows = _load(root / "caterpillar-odx" / "caterpillar_dtcs.json")
    clean, tangled = _cat_rows(rows)
    # One J1939 SPN/FMI can map to several Cat CIDs (e.g. SPN 94-4 <- CID 289-4 and 460-4): list them all.
    by_spn: dict[tuple, list[dict]] = defaultdict(list)
    for r in clean:
        if j1939_code(r.get("spn"), r.get("spn_fmi")) and _clean(r.get("spn_description")):
            by_spn[(str(r.get("mid")), _int(r["spn"]), _int(r["spn_fmi"]))].append(r)
    for (mid, spn, sfmi), rs in by_spn.items():
        label = CAT_MIDS.get(mid, f"MID {mid}")
        spn_d = _clean(rs[0].get("spn_description"))
        parts = [spn_d + "."]
        for r in rs:
            cid, cfmi, cid_d = _int(r.get("cid")), _int(r.get("cid_fmi")), _clean(r.get("cid_description"))
            if cid is not None and cfmi is not None:
                parts.append(f"Cat CID {cid}-{cfmi}" + (f": {cid_d}." if cid_d else "."))
        for c in dict.fromkeys(_cat_comment(r.get("procedure")) for r in rs):
            if c:
                parts.append(c)
        ex.dtcs.append(Dtc(code=j1939_code(spn, sfmi), text=" ".join(parts), title=spn_d, label=label, spn=spn,
                           fmi=sfmi, protocol="j1939", source=f"{CAT_SOURCE}, {label}"))
    for r in clean:
        label = CAT_MIDS.get(str(r.get("mid")), f"MID {r.get('mid')}")
        cid, cfmi, cid_d = _int(r.get("cid")), _int(r.get("cid_fmi")), _clean(r.get("cid_description"))
        if cid is None or cfmi is None or not cid_d:
            continue
        key, spn_d = j1939_code(r.get("spn"), r.get("spn_fmi")), _clean(r.get("spn_description"))
        parts = [cid_d + "."]
        if key and spn_d:
            parts.append(f"J1939 {key}: {spn_d}.")
        if _cat_comment(r.get("procedure")):
            parts.append(_cat_comment(r.get("procedure")))
        ex.dtcs.append(Dtc(code=f"Cat CID {cid} FMI {cfmi}", text=" ".join(parts), title=cid_d, label=label,
                           spn=_int(r.get("spn")) if key else None, fmi=_int(r.get("spn_fmi")) if key else None,
                           numeric=f"{cid}-{cfmi}", source=f"{CAT_SOURCE}, {label}"))
    ex.notes.append("Cat DTC text is the public catengine.info cross-reference (MID 036 engine ECM, MID 094), not a "
                    "Cat service manual, and the source states no engine model: confirm the code in Cat ET")
    ex.notes.append(f"Dropped {len(tangled)} column-interleaved row(s); their codes have clean rows: "
                    + ", ".join(f"{r.get('spn')}-{r.get('spn_fmi')}" for r in tangled))
    return ex


# Family plan: package id -> adapters ---------------------------------------------------------

PLAN: dict[str, list[Callable[[Path], Extraction]]] = {
    "isuzu": [adapt_idss],
    "hino": [adapt_hino],
    "international": [adapt_servicemaxx, adapt_navistar_md],
    "eaton": [adapt_serviceranger],
    "paccar": [adapt_paccar],
    "bendix": [adapt_bendix],
    "allison": [adapt_allison_doc],
    "caterpillar": [adapt_cat],
}
SKIPPED = {
    "servicelink": "Freightliner ServiceLink: generic SAE J1587 SID/PID catalogue and ECU addresses only, no "
                   "Freightliner fault text, and there is no Freightliner package. Not merged.",
}


# Merge ----------------------------------------------------------------------------------------

def _group_dtcs(rows: list[Dtc]) -> dict[str, dict]:
    """One entry per display code (case-insensitive); different texts become a list of meanings."""
    by: dict[str, list[Dtc]] = defaultdict(list)
    first_case: dict[str, str] = {}
    for r in rows:
        k = r.code.upper()
        first_case.setdefault(k, r.code)
        by[k].append(r)
    out = {}
    for k, rs in by.items():
        meanings: dict[str, list[Dtc]] = defaultdict(list)
        for r in rs:
            if r.text:
                meanings[(r.title or r.text).lower()].append(r)
        groups = sorted(meanings.values(), key=lambda g: (-len(g), g[0].text.lower()))
        rep = groups[0][0] if groups else rs[0]
        if not groups:
            text = None
        elif len(groups) == 1:
            labels = sorted({r.label for r in groups[0] if r.label})
            text = groups[0][0].text
            if labels and len(labels) <= MAX_LABELS and len(rs) > 1:
                text += f" (Modules: {', '.join(labels)}.)"
        else:
            lines = []
            for g in groups[:MAX_MEANINGS]:
                labels = sorted({r.label for r in g if r.label})
                lab = ", ".join(labels[:MAX_LABELS]) + (f" and {len(labels) - MAX_LABELS} more" if len(labels) > MAX_LABELS else "")
                lines.append(f"- {g[0].title or g[0].text}" + (f" [{lab}]" if lab else ""))
            more = f"{NL}- ... {len(groups) - MAX_MEANINGS} more meaning(s) in the source" if len(groups) > MAX_MEANINGS else ""
            text = (f"{first_case[k]} has {len(groups)} different meanings depending on the module. Check the "
                    f"code against the module that reported it:{NL}" + NL.join(lines) + more)
        spns = {(r.spn, r.fmi) for r in rs if r.spn is not None and r.fmi is not None}
        sev = {r.severity for r in rs if r.severity}
        out[k] = {
            "display_code": first_case[k], "text": text,
            "spn": next(iter(spns))[0] if len(spns) == 1 else None,
            "fmi": next(iter(spns))[1] if len(spns) == 1 else None,
            "numeric": rep.numeric if len({r.numeric for r in rs if r.numeric}) == 1 else None,
            "protocol": rep.protocol if len({r.protocol for r in rs if r.protocol}) == 1 else None,
            "severity": next(iter(sev)) if len(sev) == 1 else None,
            "source": rep.source + (f"; {len({r.source for r in rs}) - 1} more source table(s)" if len({r.source for r in rs}) > 1 else ""),
        }
    return out


def _system(code: str) -> str | None:
    return {"P": "powertrain", "B": "body", "C": "chassis", "U": "network"}.get(code[:1].upper()) \
        if re.match(r"^[PBCU][0-9A-F]{4}", code, re.I) else None


def merge_into_tree(package_dir: Path, out: Path, extractions: list[Extraction]) -> dict:
    if out.exists():
        shutil.rmtree(out)
    shutil.copytree(package_dir, out)
    for p in out.glob("*.gseoem"):
        p.unlink()
    read = lambda name: json.loads((out / name).read_text(encoding="utf-8")) if (out / name).exists() else []
    manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    dtcs, pids, ecus, vehicles = read("dtcs.json"), read("pids.json"), read("ecus.json"), read("vehicles.json")
    stats: dict[str, Any] = {"tools": [e.tool for e in extractions]}
    notes = [n for e in extractions for n in e.notes]
    if notes:
        stats["notes"] = notes

    # ECUs
    ecu_ids = {str(e.get("id")) for e in ecus}
    key_to_id: dict[str, str] = {}
    added_ecus = 0
    for ex in extractions:
        for e in ex.ecus:
            eid = _safe_id(e.key, 60)
            key_to_id[e.key] = eid
            if eid in ecu_ids:
                continue
            ecu_ids.add(eid)
            row = {"id": eid, "name": e.name, "description": e.description, "request_id": e.request_id,
                   "response_id": e.response_id, "target_address": None,
                   "source_address": e.source_address, "protocols": sorted(set(e.protocols)), "source": e.source}
            if e.request_id is not None:
                row["is_extended"] = e.request_id > 0x7FF
            ecus.append(row)
            added_ecus += 1
    stats["added_ecus"] = added_ecus

    # DTCs
    grouped = _group_dtcs([d for ex in extractions for d in ex.dtcs])
    by_code = {str(d.get("display_code", "")).upper(): d for d in dtcs}
    filled = added = kept = 0
    for k, g in grouped.items():
        cur = by_code.get(k)
        if cur is None:
            if not g["text"] and g["spn"] is None:
                continue
            dtcs.append({"display_code": g["display_code"], "numeric_code": g["numeric"], "description": g["text"],
                         "system": _system(g["display_code"]), "severity": g["severity"], "spn": g["spn"],
                         "fmi": g["fmi"], "protocol": g["protocol"], "source": g["source"]})
            by_code[k] = dtcs[-1]
            added += 1
            continue
        if cur.get("description") is None and g["text"]:
            cur["description"] = g["text"]
            cur["source"] = ((cur.get("source") or "") + " || text: " + g["source"]).strip(" |")
            filled += 1
        elif g["text"]:
            kept += 1
        for f, v in (("spn", g["spn"]), ("fmi", g["fmi"]), ("numeric_code", g["numeric"]),
                     ("severity", g["severity"]), ("protocol", g["protocol"])):
            if cur.get(f) is None and v is not None:
                cur[f] = v
    stats.update({"dtcs_added": added, "dtc_text_filled": filled, "dtc_existing_text_kept": kept})

    # PIDs: dedupe identical definitions; ids are tool-prefixed and unique.
    used = {str(p.get("id")) for p in pids}
    seen = {(str(p.get("name") or "").lower(), p.get("unit"), p.get("scale"), p.get("offset")) for p in pids}
    pid_added = 0
    for ex in extractions:
        prefix = _safe_id(ex.tool.split()[-1].lower() if len(ex.tool.split()) > 1 else ex.tool.lower(), 12)
        for p in ex.pids:
            sig = (p.name.lower(), p.unit, p.scale, p.offset)
            if sig in seen:
                continue
            seen.add(sig)
            pid = f"{prefix}_{_safe_id(p.name, 40)}"
            if pid in used:
                pid = f"{pid[:50]}_{hashlib.sha1(json.dumps(sig, default=str).encode()).hexdigest()[:8]}"
            n = 1
            while pid in used:
                pid = f"{pid[:58]}_{n}"
                n += 1
            used.add(pid)
            row = {"id": pid, "name": p.name, "description": p.description or p.name, "unit": p.unit,
                   "scaling_kind": p.scaling_kind if p.scaling_kind != "enumeration" or p.enum_values else "linear",
                   "scale": p.scale, "offset": p.offset, "enum_values": p.enum_values, "bits": [],
                   "source": p.source, **p.extra}
            if p.ecu_key and p.ecu_key in key_to_id:
                row["ecu_id"] = key_to_id[p.ecu_key]
            pids.append(row)
            pid_added += 1
    stats["pids_added"] = pid_added

    # Vehicles
    vkeys = {(v.get("make"), v.get("model"), v.get("engine"), v.get("year")) for v in vehicles}
    veh_added = 0
    for ex in extractions:
        for v in ex.vehicles:
            k = (v.make, v.model, v.engine, v.year)
            if k in vkeys:
                continue
            vkeys.add(k)
            vehicles.append({"year": v.year if v.year and 1900 <= v.year <= 2100 else None, "make": v.make,
                             "model": v.model, "region": "heavy_duty", "engine": v.engine,
                             "ecu_ids": [key_to_id[x] for x in v.ecu_keys if x in key_to_id], "source": v.source})
            veh_added += 1
    stats["vehicles_added"] = veh_added

    for name, obj in (("dtcs.json", dtcs), ("pids.json", pids), ("ecus.json", ecus), ("vehicles.json", vehicles)):
        if len(json_bytes(obj)) > MAX_JSON_BYTES:
            raise SystemExit(f"{manifest['id']}: {name} would exceed 64 MiB; split the family first")

    old = manifest["version"]
    major, minor, _ = (int(x) for x in old.split("."))
    manifest["version"] = f"{major}.{minor + 1}.0"
    manifest["tier"] = compute_tier(pids, ecus)
    caps = [c for c in manifest.get("capabilities", []) if c in model.KNOWN_CAPABILITIES]
    if dtcs and "read_dtc" not in caps:
        caps.append("read_dtc")
    if pids and "live_data" not in caps:
        caps.append("live_data")
    manifest["capabilities"] = caps
    stamp = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    tools = ", ".join(stats["tools"])
    manifest["source"] = (manifest.get("source", "").rstrip(".")
                          + f"; merged vendor tool extraction(s) ({stamp}): {tools}; developer-side, no vendor "
                            "binaries, calibrations or manuals bundled.")
    manifest["coverage_note"] = (manifest.get("coverage_note", "").rstrip() +
        f" {tools} rows added {stamp}: DTC text is the tool's own catalogue/manual text with its source on each row "
        "(existing text kept where present); a code with different meanings in different modules lists each one. "
        "PID scale/offset only where the tool states them. Coding, actuator, reset and write content is not "
        "included, and no vehicle fitment beyond the tool's own catalogue is claimed.")
    if notes:
        manifest["coverage_note"] += " " + " ".join(n.rstrip(".") + "." for n in notes)
    manifest["files"] = []
    for name, obj in (("manifest.json", manifest), ("dtcs.json", dtcs), ("pids.json", pids), ("ecus.json", ecus),
                      ("vehicles.json", vehicles)):
        (out / name).write_bytes(json_bytes(obj))
    report = read("import_report.json") or {}
    if isinstance(report, list):
        report = {"previous": report}
    report.setdefault("vendor_tool_merges", []).append({"date": stamp, "old_version": old,
                                                         "new_version": manifest["version"], **stats})
    (out / "import_report.json").write_bytes(json_bytes(report))
    gseoem = out / f"{manifest['id']}-{manifest['version']}.gseoem"
    built = build_package(out, gseoem)
    val = validate_path(gseoem)
    result = {"package": manifest["id"], "old_version": old, "new_version": manifest["version"],
              "tier": manifest["tier"], "valid": val.ok, "errors": val.errors[:10], "bytes": built["bytes"],
              "counts": {"dtcs": len(dtcs), "pids": len(pids), "ecus": len(ecus), "vehicles": len(vehicles)},
              **stats, "gseoem": str(gseoem)}
    if not val.ok:
        raise SystemExit(f"{manifest['id']}: package does not validate: " + "; ".join(val.errors[:10]))
    return result


def package_dir_for(packages: Path, pkg_id: str) -> Path:
    """The tree holding the newest version of a package id (allison's lives in allison-0.2.0/)."""
    best = None
    for m in packages.glob("*/manifest.json"):
        man = json.loads(m.read_text(encoding="utf-8"))
        if man.get("id") != pkg_id:
            continue
        v = tuple(int(x) for x in man["version"].split("."))
        if best is None or v > best[0]:
            best = (v, m.parent)
    if best is None:
        raise SystemExit(f"no package tree for {pkg_id}")
    return best[1]


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Merge vendor tool extractions into OEM package trees")
    ap.add_argument("--root", type=Path, required=True, help="E-tech output folder holding the *-odx extractions")
    ap.add_argument("--packages", type=Path, default=Path("../../data/oem-packages"))
    ap.add_argument("--out", type=Path, default=Path("out/vendor-tools"))
    ap.add_argument("--only", default=None, help="comma-separated package ids")
    args = ap.parse_args(argv)
    only = {x.strip() for x in args.only.split(",")} if args.only else None
    results = []
    for pkg_id, adapters in PLAN.items():
        if only and pkg_id not in only:
            continue
        src = package_dir_for(args.packages.resolve(), pkg_id)
        exs = [a(args.root.resolve()) for a in adapters]
        res = merge_into_tree(src, args.out.resolve() / src.name, exs)
        results.append(res)
        print(json.dumps({k: v for k, v in res.items() if k != "errors"}), flush=True)
    for k, why in SKIPPED.items():
        print(f"skipped {k}: {why}")
    (args.out.resolve() / "vendor_tools_summary.json").write_bytes(json_bytes({"results": results, "skipped": SKIPPED}))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
