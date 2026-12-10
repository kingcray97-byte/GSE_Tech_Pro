"""Readers for community CAN data: DBC and KCD files (broadcast messages) and Torque Pro PID CSVs.

Output records are ready for ``signals.json`` (``OemCanMessage``) and ``pids.json`` (``OemPid`` with the
format-2 request fields). Nothing here guesses a value: a field the file does not give stays null, and an
equation that is not linear in its raw bytes keeps scale/offset null with the equation in the description.

- DBC: ``BO_`` / ``SG_`` / ``VAL_`` / ``CM_`` and the ``GenMsgCycleTime`` attribute. Start bits keep DBC numbering
  (``@1`` little endian, ``@0`` big endian with the MSB as start bit). ``VECTOR__INDEPENDENT_SIG_MSG`` is skipped.
- KCD (Kayak): little-endian ``offset`` is the LSB in DBC numbering. Big-endian ``offset`` is the LSB counted
  MSB-first (bit 0 = MSB of byte 0); it is converted to the DBC start bit of the MSB. Checked on the Mazda RX-8
  ``0x201`` RPM signal (offset 15, length 16 = bytes 0-1).
- Torque CSV: ``ModeAndPID`` (``0x22F40D`` / ``2101`` / ``010C``), ``Equation`` with byte letters (A = first byte
  after the echoed identifier, then B..Z, AA..), ``Header`` (request CAN id), min/max/unit.
"""

from __future__ import annotations

import ast
import csv
import io
import math
import re
import xml.etree.ElementTree as ET

INDEPENDENT_MSG = 0xC0000000

_BO = re.compile(r"^BO_\s+(\d+)\s+(\S+?)\s*:\s*(\d+)\s+(\S+)")
_SG = re.compile(r'^SG_\s+(\S+)\s*(M|m\d+M?)?\s*:\s*(\d+)\|(\d+)@([01])([+-])\s*\(\s*([^,]+?)\s*,\s*([^)]+?)\s*\)'
                 r'\s*\[\s*([^|\]]*)\|([^\]]*)\]\s*"([^"]*)"')
_VAL = re.compile(r'^VAL_\s+(\d+)\s+(\S+)\s+(.*);', re.S)
_VAL_PAIR = re.compile(r'(-?\d+)\s+"([^"]*)"')
_CM_SG = re.compile(r'^CM_\s+SG_\s+(\d+)\s+(\S+)\s+"((?:[^"\\]|\\.)*)"\s*;', re.S)
_CM_BO = re.compile(r'^CM_\s+BO_\s+(\d+)\s+"((?:[^"\\]|\\.)*)"\s*;', re.S)
_CYCLE = re.compile(r'^BA_\s+"GenMsgCycleTime"\s+BO_\s+(\d+)\s+(\d+)\s*;')


def _num(text: str) -> float | None:
    try:
        value = float(text)
    except (TypeError, ValueError):
        return None
    return value if math.isfinite(value) else None


def _statements(text: str) -> list[str]:
    """Top-level DBC statements; multi-line CM_/VAL_ statements are joined until their quotes close and a ';' ends
    them. The bare keywords listed under NS_ are not statements."""
    out: list[str] = []
    buf: list[str] = []

    def complete(parts: list[str]) -> bool:
        joined = " ".join(parts)
        return joined.rstrip().endswith(";") and (joined.count('"') - joined.count('\\"')) % 2 == 0

    for raw in text.splitlines():
        line = raw.strip()
        if buf:
            buf.append(line)
            if complete(buf):
                out.append(" ".join(buf))
                buf = []
            continue
        if re.match(r"^(CM_|VAL_)\s+\S", line) and not complete([line]):
            buf = [line]
            continue
        out.append(line)
    if buf:
        out.append(" ".join(buf))
    return out


def parse_dbc(text: str) -> list[dict]:
    """Messages (``OemCanMessage`` dicts without id/source/confidence) from DBC text."""
    messages: dict[int, dict] = {}
    current: dict | None = None
    for line in _statements(text):
        m = _BO.match(line)
        if m:
            raw = int(m.group(1))
            if raw == INDEPENDENT_MSG:
                current = None
                continue
            current = {"raw": raw, "name": m.group(2), "can_id": raw & 0x1FFFFFFF, "is_extended": bool(raw & 0x80000000),
                       "length_bytes": int(m.group(3)), "transmitter": None if m.group(4) == "Vector__XXX" else m.group(4),
                       "description": None, "cycle_time_ms": None, "signals": []}
            messages[raw] = current
            continue
        m = _SG.match(line)
        if m and current is not None:
            mux = m.group(2) or ""
            scale, offset = _num(m.group(7)), _num(m.group(8))
            lo, hi = _num(m.group(9)), _num(m.group(10))
            current["signals"].append({
                "name": m.group(1), "description": None, "start_bit": int(m.group(3)), "bit_length": int(m.group(4)),
                "byte_order": "little_endian" if m.group(5) == "1" else "big_endian", "is_signed": m.group(6) == "-",
                "scale": 1.0 if scale is None else scale, "offset": 0.0 if offset is None else offset,
                # DBC writes 0|0 when no range is known.
                "minimum": None if lo == hi == 0 else lo, "maximum": None if lo == hi == 0 else hi,
                "unit": m.group(11).strip() or None, "enum_values": [],
                "is_multiplexer": mux.endswith("M"),
                "multiplex_value": int(mux[1:].rstrip("M")) if mux.startswith("m") else None,
            })
            continue
        if not line.startswith(("SG_", "BO_")):
            current = None if line and not line.startswith("SG_") else current
        m = _VAL.match(line)
        if m and int(m.group(1)) in messages:
            sig = next((s for s in messages[int(m.group(1))]["signals"] if s["name"] == m.group(2)), None)
            if sig is not None:
                sig["enum_values"] = [{"value": int(v), "name": n} for v, n in _VAL_PAIR.findall(m.group(3))
                                      if -2**31 <= int(v) < 2**31]
            continue
        m = _CM_SG.match(line)
        if m and int(m.group(1)) in messages:
            sig = next((s for s in messages[int(m.group(1))]["signals"] if s["name"] == m.group(2)), None)
            if sig is not None:
                sig["description"] = m.group(3).replace('\\"', '"').strip() or None
            continue
        m = _CM_BO.match(line)
        if m and int(m.group(1)) in messages:
            messages[int(m.group(1))]["description"] = m.group(2).replace('\\"', '"').strip() or None
            continue
        m = _CYCLE.match(line)
        if m and int(m.group(1)) in messages and int(m.group(2)) > 0:
            messages[int(m.group(1))]["cycle_time_ms"] = int(m.group(2))
    return list(messages.values())


def _kcd_start_bit(offset: int, length: int, big_endian: bool) -> int:
    if not big_endian:
        return offset
    msb = offset - (length - 1)  # MSB-first numbering
    return 8 * (msb // 8) + (7 - msb % 8)


def parse_kcd(text: str) -> list[dict]:
    """Messages from a Kayak KCD file (all buses)."""
    root = ET.fromstring(text)
    ns = root.tag[:root.tag.index("}") + 1] if root.tag.startswith("{") else ""
    nodes = {n.get("id"): n.get("name") for n in root.iter(f"{ns}Node")}
    out = []
    for bus in root.iter(f"{ns}Bus"):
        for msg in bus.iter(f"{ns}Message"):
            raw = msg.get("id", "0")
            can_id = int(raw, 16) if raw.lower().startswith("0x") else int(raw)
            producer = [nodes.get(r.get("id")) for r in msg.iter(f"{ns}NodeRef")]
            interval = msg.get("interval")
            length = msg.get("length")
            signals = []

            def add(sig, mux_value=None, is_mux=False):
                off, ln = int(sig.get("offset", "0")), int(sig.get("length", "1"))
                big = sig.get("endianess", "little") == "big"
                val = sig.find(f"{ns}Value")
                labels = [{"value": int(lb.get("value")), "name": lb.get("name")}
                          for lb in sig.iter(f"{ns}Label") if lb.get("value", "").lstrip("-").isdigit() and lb.get("name")]
                signals.append({
                    "name": sig.get("name"), "description": (sig.findtext(f"{ns}Notes") or "").strip() or None,
                    "start_bit": _kcd_start_bit(off, ln, big), "bit_length": ln,
                    "byte_order": "big_endian" if big else "little_endian",
                    "is_signed": val is not None and val.get("type") == "signed",
                    "scale": _num(val.get("slope", "1")) if val is not None else 1.0,
                    "offset": _num(val.get("intercept", "0")) if val is not None else 0.0,
                    "minimum": _num(val.get("min")) if val is not None and val.get("min") else None,
                    "maximum": _num(val.get("max")) if val is not None and val.get("max") else None,
                    "unit": (val.get("unit") if val is not None else None) or None,
                    "enum_values": labels, "is_multiplexer": is_mux, "multiplex_value": mux_value,
                })

            for child in msg:
                tag = child.tag[len(ns):]
                if tag == "Signal":
                    add(child)
                elif tag == "Multiplex":
                    add(child, is_mux=True)
                    for group in child.iter(f"{ns}MuxGroup"):
                        for sig in group.iter(f"{ns}Signal"):
                            add(sig, mux_value=int(group.get("count", "0")))
            for s in signals:
                s["scale"] = 1.0 if s["scale"] is None else s["scale"]
                s["offset"] = 0.0 if s["offset"] is None else s["offset"]
            out.append({"name": msg.get("name"), "can_id": can_id, "is_extended": msg.get("format") == "extended",
                        "length_bytes": int(length) if length and length.isdigit() else None,
                        "transmitter": ", ".join(p for p in producer if p) or None,
                        "description": (msg.findtext(f"{ns}Notes") or "").strip() or None,
                        "cycle_time_ms": int(interval) if interval and interval.isdigit() and int(interval) > 0 else None,
                        "signals": signals, "bus": bus.get("name"),
                        "bitrate": int(bus.get("baudrate")) if (bus.get("baudrate") or "").isdigit() else None})
    return out


# ------------------------------------------------------------------ Torque PIDs

def letter_index(name: str) -> int:
    """A=0 .. Z=25, AA=26 .. (Torque byte letters)."""
    n = 0
    for ch in name:
        n = n * 26 + (ord(ch) - 64)
    return n - 1


_LETTER = re.compile(r"\b([A-Z]{1,2})\b")
_ALLOWED = (ast.Expression, ast.BinOp, ast.UnaryOp, ast.Constant, ast.Name, ast.Load, ast.Add, ast.Sub, ast.Mult,
            ast.Div, ast.USub, ast.UAdd, ast.Call, ast.Pow)


def _compile(expr: str):
    tree = ast.parse(expr.replace("^", "**"), mode="eval")
    for node in ast.walk(tree):
        if not isinstance(node, _ALLOWED):
            raise ValueError(f"unsupported syntax {type(node).__name__}")
        if isinstance(node, ast.Call) and not (isinstance(node.func, ast.Name) and node.func.id == "signed"
                                               and len(node.args) == 1):
            raise ValueError("only signed(x) is supported")
        if isinstance(node, ast.Name) and node.id != "signed" and not re.fullmatch(r"[A-Z]{1,2}", node.id):
            raise ValueError(f"unknown name {node.id}")
    return compile(tree, "<equation>", "eval")


def _signed(v):
    v = int(v)
    return v - 256 if v >= 128 else v


def analyse_equation(equation: str) -> dict:
    """Byte position and linear scaling of a Torque equation, or the reason it is not linear.

    Linear means value = scale * R + offset, where R is the big-endian integer of the consecutive bytes used
    (signed when ``signed(`` wraps the first byte). Checked at several raw values, not assumed.
    """
    eq = (equation or "").strip()
    if not eq:
        return {"linear": False, "reason": "no equation"}
    if "{" in eq or ":" in eq:
        return {"linear": False, "reason": "bit-level syntax"}
    try:
        code = _compile(eq)
    except (SyntaxError, ValueError) as exc:
        return {"linear": False, "reason": str(exc)}
    letters = sorted({letter_index(x) for x in _LETTER.findall(eq) if x != "signed"})
    if not letters:
        return {"linear": False, "reason": "no byte letters"}
    first, last = letters[0], letters[-1]
    if last - first + 1 != len(letters) or len(letters) > 8:
        return {"linear": False, "reason": "bytes not consecutive", "byte_offset": first}
    n = len(letters)
    is_signed = bool(re.search(r"signed\(\s*" + re.escape(_name(first)) + r"\s*\)", eq))

    def value(raw: int):
        env = {"signed": _signed}
        for i in range(n):
            env[_name(first + i)] = (raw >> (8 * (n - 1 - i))) & 0xFF
        return eval(code, {"__builtins__": {}}, env)  # noqa: S307 - AST checked above: arithmetic only

    top = 1 << (8 * n)
    samples = [0, 1, 2, 255, 256 % top, top // 3, top // 2 - 1, top - 1]

    def as_int(raw):
        return raw - top if is_signed and raw >= top // 2 else raw
    try:
        pts = [(as_int(r), float(value(r))) for r in samples]
    except (ZeroDivisionError, OverflowError, TypeError, ValueError) as exc:
        return {"linear": False, "reason": str(exc), "byte_offset": first, "bit_length": 8 * n}
    (x0, y0), (x1, y1) = pts[0], pts[-1]
    if x1 == x0:
        return {"linear": False, "reason": "degenerate", "byte_offset": first, "bit_length": 8 * n}
    scale = (y1 - y0) / (x1 - x0)
    offset = y0 - scale * x0
    ok = all(abs(scale * x + offset - y) <= 1e-6 * max(1.0, abs(y)) for x, y in pts)
    if not ok:
        return {"linear": False, "reason": "not linear in the raw value", "byte_offset": first, "bit_length": 8 * n,
                "is_signed": is_signed}
    return {"linear": True, "byte_offset": first, "bit_length": 8 * n, "is_signed": is_signed,
            "scale": round(scale, 12), "offset": round(offset, 12)}


def _name(index: int) -> str:
    s = ""
    index += 1
    while index:
        index, rem = divmod(index - 1, 26)
        s = chr(65 + rem) + s
    return s


def parse_mode_pid(text: str) -> tuple[int | None, int | None]:
    """``0x22F40D`` / ``22F40D`` -> (0x22, 0xF40D); ``2101`` -> (0x21, 0x01); ``010C`` -> (0x01, 0x0C)."""
    t = (text or "").strip().lower()
    t = t[2:] if t.startswith("0x") else t
    if not re.fullmatch(r"[0-9a-f]{4,6}", t):
        return None, None
    service = int(t[:2], 16)
    ident = int(t[2:], 16)
    return service, ident


def parse_torque_csv(text: str) -> list[dict]:
    """Rows of a Torque Pro PID CSV: name, short name, service, identifier, equation analysis, header, limits."""
    sample = text.lstrip("﻿")
    reader = csv.reader(io.StringIO(sample), skipinitialspace=True)
    rows = list(reader)
    if not rows:
        return []
    head = [h.strip().strip('"').lower() for h in rows[0]]
    col = {h: i for i, h in enumerate(head)}
    if "modeandpid" not in col or "equation" not in col:
        return []

    def cell(row, name):
        i = col.get(name)
        return row[i].strip() if i is not None and i < len(row) else ""

    out = []
    for row in rows[1:]:
        name = cell(row, "name")
        mode_pid = cell(row, "modeandpid")
        if not name or not mode_pid or name.startswith("#"):
            continue
        service, ident = parse_mode_pid(mode_pid)
        header = cell(row, "header")
        try:
            req = int(header, 16) if header else None
        except ValueError:
            req = None
        out.append({"name": name, "short_name": cell(row, "shortname") or None, "mode_pid": mode_pid,
                    "service": service, "identifier": ident, "equation": cell(row, "equation"),
                    "analysis": analyse_equation(cell(row, "equation")), "minimum": _num(cell(row, "min value")),
                    "maximum": _num(cell(row, "max value")), "unit": cell(row, "units") or None, "header": req,
                    "extra": [c.strip() for i, c in enumerate(row) if i >= len(head) or head[i] not in (
                        "name", "shortname", "modeandpid", "equation", "min value", "max value", "units", "header")
                        if c and c.strip()]})
    return out


def obd_response_id(request_id: int | None) -> int | None:
    """ISO 15765-4: physical request 0x7E0-0x7E7 is answered on request + 8. Other ids: unknown (None)."""
    if request_id is not None and 0x7E0 <= request_id <= 0x7E7:
        return request_id + 8
    return None
