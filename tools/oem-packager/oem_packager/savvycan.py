"""Bus-capture data: SavvyCAN staging folders, DBC/KCD files and the gap list that says what to capture.

Three entry points, all developer-side and stdlib only:

* ``import_savvycan`` reads a staging folder laid out like ``templates/savvycan/`` (what a scan tool read from a
  vehicle, with the SavvyCAN capture as evidence) and adds it to a package source tree: ECU addressing, PID
  request fields, units and scaling, DTC wording, service templates, vehicles, and the DID / routine id / reset
  type that onboard tests need. With ``into`` it updates an existing tree; with ``package.json`` and ``out`` it
  starts a new one.
* ``import_dbc`` adds the broadcast messages of DBC or KCD files (for example one saved from SavvyCAN's DBC
  editor) to ``signals.json``.
* ``gaps`` lists what a tree is missing and can write a staging folder pre-filled with those rows.

Rules (AGENTS.md rule 5, ADR-015): nothing is guessed. A row without evidence is rejected and listed in the
report. Existing values are never overwritten unless ``overwrite`` is set; a capture that disagrees with the
tree is reported as a conflict. Scale and offset are fitted from two or more readings, or taken from a cited
standard and checked against the readings. Captures that the app marked as simulated are refused. Captures
are read in place and never copied into the package.
"""

from __future__ import annotations

import csv
import hashlib
import json
import math
import re
from fractions import Fraction
from pathlib import Path

from . import canid, model, source
from .automotive import (_cell, _read_json, _write_sections, fix_id, parse_bool, parse_hex_id, parse_int,
                         read_csv)
from .package import PackageError, check_source, json_bytes

STAGING_FILES = ("package.json", "vehicles.csv", "sessions.csv", "ecus.csv", "data_items.csv", "observations.csv",
                 "dtcs.csv", "services.csv", "onboard_tests.csv")
SIMULATED_ASC_MARKER = "// simulated"  # CanLogFormats.SimulatedMarker in GseTechPro.Devices
APP_CSV_HEADER = "time_s,id_hex,extended,remote,dlc,data_hex,simulated"  # CsvCanLog.Header
# A response is matched to a reading when it is this close in time (seconds).
MATCH_WINDOW_S = 2.0
# Capability a state-changing UDS service asks for when services.csv does not name one.
SERVICE_CAPABILITY = {0x14: "clear_dtc", 0x2E: "write_data", 0x2F: "actuator_test", 0x31: "actuator_test",
                      0x11: "reset_services", 0x27: "write_data"}
_EVIDENCE_SESSION = re.compile(r"\b([A-Za-z0-9_-]+)@\d")


# --------------------------------------------------------------------------------------------- captures


class Frame(tuple):
    """(time_s, can_id, is_extended, data bytes)."""
    __slots__ = ()

    def __new__(cls, t: float, can_id: int, ext: bool, data: bytes):
        return super().__new__(cls, (t, can_id, ext, data))

    t = property(lambda self: self[0])
    can_id = property(lambda self: self[1])
    ext = property(lambda self: self[2])
    data = property(lambda self: self[3])


def read_capture(path: Path) -> dict:
    """Frames of a SavvyCAN CSV (GVRET layout), the app's CSV export, or a Vector ASCII ``.asc`` log."""
    text = path.read_text(encoding="utf-8-sig", errors="replace")
    first = text.split("\n", 1)[0].strip()
    if path.suffix.lower() == ".asc":
        return _read_asc(text)
    if first.lower() == APP_CSV_HEADER:
        return _read_app_csv(text)
    if first.lower().startswith("time stamp,id"):
        return _read_savvycan_csv(text)
    raise PackageError(f"{path.name}: unknown capture format (header '{first[:60]}'); "
                       "save it as SavvyCAN CSV, the app's CSV export, or .asc")


def _read_savvycan_csv(text: str) -> dict:
    rows = list(csv.reader(text.splitlines()))
    head = [h.strip().lower() for h in rows[0]]
    col = {h: i for i, h in enumerate(head)}
    data_cols = [col[h] for h in sorted((h for h in col if re.fullmatch(r"d\d+", h)), key=lambda h: int(h[1:]))]
    frames = []
    for row in rows[1:]:
        if not row or not row[0].strip():
            continue
        try:
            # SavvyCAN writes the time stamp in microseconds.
            t = int(row[col["time stamp"]].strip()) / 1_000_000
            can_id = int(row[col["id"]].strip(), 16)
            ext = row[col["extended"]].strip().lower() in ("true", "1") if "extended" in col else can_id > 0x7FF
            length = int(row[col["len"]].strip()) if "len" in col else len(data_cols)
            data = bytes(int(row[i].strip(), 16) for i in data_cols[:length] if i < len(row) and row[i].strip())
        except (ValueError, KeyError, IndexError):
            continue
        frames.append(Frame(t, can_id, ext, data))
    return {"format": "savvycan-csv", "frames": frames, "simulated": False}


def _read_app_csv(text: str) -> dict:
    frames, simulated = [], False
    for line in text.splitlines()[1:]:
        parts = line.strip().split(",")
        if len(parts) < 6:
            continue
        try:
            t = float(parts[0])
            can_id = int(parts[1], 16)
            data = bytes.fromhex(parts[5])
        except ValueError:
            continue
        if parts[3] == "1":
            continue  # remote frame
        simulated = simulated or (len(parts) > 6 and parts[6].strip() == "1")
        frames.append(Frame(t, can_id, parts[2] == "1", data))
    return {"format": "gse-csv", "frames": frames, "simulated": simulated}


_ASC_FRAME = re.compile(r"^\s*(\d+(?:\.\d+)?)\s+\d+\s+([0-9A-Fa-f]+)(x?)\s+(?:Rx|Tx)\s+d\s+(\d+)((?:\s+[0-9A-Fa-f]{2})*)")


def _read_asc(text: str) -> dict:
    frames, simulated = [], False
    for line in text.splitlines():
        if line.strip().lower() == SIMULATED_ASC_MARKER:
            simulated = True
            continue
        m = _ASC_FRAME.match(line)
        if not m:
            continue
        data = bytes(int(b, 16) for b in m.group(5).split())[: int(m.group(4))]
        frames.append(Frame(float(m.group(1)), int(m.group(2), 16), bool(m.group(3)), data))
    return {"format": "asc", "frames": frames, "simulated": simulated}


def isotp_messages(frames: list[Frame], can_id: int) -> list[tuple[float, bytes]]:
    """ISO 15765-2 payloads sent on ``can_id`` (single frames, and first + consecutive frames), with the time
    of the frame that completed each one."""
    out = []
    pending: bytearray | None = None
    expected = 0
    for f in frames:
        if f.can_id != can_id or not f.data:
            continue
        pci = f.data[0] >> 4
        if pci == 0:
            length = f.data[0] & 0x0F
            if length and length < len(f.data):
                out.append((f.t, bytes(f.data[1:1 + length])))
            pending = None
        elif pci == 1 and len(f.data) >= 2:
            expected = ((f.data[0] & 0x0F) << 8) | f.data[1]
            pending = bytearray(f.data[2:])
        elif pci == 2 and pending is not None:
            pending += f.data[1:]
            if len(pending) >= expected:
                out.append((f.t, bytes(pending[:expected])))
                pending = None
    return out


def _identifier_width(service: int, identifier: int) -> int:
    return 2 if service in (0x22, 0x2E, 0x2F) or identifier > 0xFF else 1


def value_bytes(payload: bytes, service: int, identifier: int, byte_start: int, byte_length: int) -> bytes | None:
    """The value bytes of a positive response that echoes ``service``/``identifier``; None when it does not."""
    width = _identifier_width(service, identifier)
    echo = bytes([service + 0x40]) + identifier.to_bytes(width, "big")
    if not payload.startswith(echo):
        return None
    start = len(echo) + byte_start
    chunk = payload[start:start + byte_length]
    return chunk if len(chunk) == byte_length else None


def raw_value(chunk: bytes, *, signed: bool, little: bool) -> int:
    return int.from_bytes(chunk, "little" if little else "big", signed=signed)


# --------------------------------------------------------------------------------------------- scaling


def _decimals(text: str) -> int:
    t = text.strip()
    return len(t.split(".", 1)[1]) if "." in t else 0


def _fits(scale: float, offset: float, points) -> bool:
    return all(abs(scale * x + offset - y) <= tol for x, y, tol in points)


def fit_linear(points: list[tuple[int, float, float]]) -> tuple[float, float] | None:
    """Scale and offset that reproduce every (raw, displayed, tolerance) point, preferring the simplest numbers
    (for example 0.25 rather than 0.2500003). None when fewer than two distinct raw values or no line fits."""
    if len({x for x, _y, _t in points}) < 2:
        return None
    n = len(points)
    mx = sum(x for x, _y, _t in points) / n
    my = sum(y for _x, y, _t in points) / n
    sxx = sum((x - mx) ** 2 for x, _y, _t in points)
    scale = sum((x - mx) * (y - my) for x, y, _t in points) / sxx
    offset = my - scale * mx
    candidates = []
    for limit in (1, 2, 4, 5, 8, 10, 16, 20, 32, 64, 100, 128, 256, 1000, 1024, 10000, 65536):
        frac = Fraction(scale).limit_denominator(limit)
        candidates.append(float(frac))
    for digits in range(0, 10):
        candidates.append(round(scale, digits))
    for cand in candidates:
        if cand == 0:
            continue
        off = my - cand * mx
        for odigits in range(0, 7):
            o = round(off, odigits)
            if _fits(cand, o, points):
                return cand, o
    if _fits(scale, offset, points):
        return float(f"{scale:.9g}"), float(f"{offset:.9g}")
    return None


# --------------------------------------------------------------------------------------------- staging


def _evidence(row: dict, where: str, report: dict, sessions: dict) -> str | None:
    ev = _cell(row, "evidence")
    if not ev:
        report["rejected"].append(f"{where}: no evidence (session@time or a citation); row skipped")
        return None
    for sid in _EVIDENCE_SESSION.findall(ev):
        if sid not in sessions and not re.fullmatch(r"(?i)(sae|iso|j\d+).*", sid):
            report["warnings"].append(f"{where}: evidence names session '{sid}', which is not in sessions.csv")
    return ev


def _rows(staging: Path, name: str) -> list[dict]:
    path = staging / name
    return read_csv(path) if path.is_file() else []


def _byte_order(text, where) -> str:
    value = (text or "big").strip().lower()
    if value in ("big", "big_endian", "motorola", "msb"):
        return "big_endian"
    if value in ("little", "little_endian", "intel", "lsb"):
        return "little_endian"
    raise PackageError(f"{where}: byte_order '{text}' must be big or little")


def _number(text, field, where):
    value = (text or "").strip()
    if not value:
        return None
    try:
        out = float(value)
    except ValueError as exc:
        raise PackageError(f"{where}: {field} '{value}' is not a number") from exc
    if not math.isfinite(out):
        raise PackageError(f"{where}: {field} must be finite")
    return int(out) if out.is_integer() and "." not in value and "e" not in value.lower() else out


def read_sessions(staging: Path, report: dict) -> tuple[dict, dict]:
    """sessions.csv rows by id, and each session's capture frames."""
    sessions, frames = {}, {}
    for i, row in enumerate(_rows(staging, "sessions.csv"), 2):
        sid = _cell(row, "session_id")
        if not sid:
            continue
        sessions[sid] = row
        rel = _cell(row, "capture_file") or f"captures/{sid}.csv"
        path = staging / rel
        entry = {"session_id": sid, "capture_file": rel, "date": _cell(row, "date"),
                 "scan_tool": _cell(row, "scan_tool"), "scan_tool_version": _cell(row, "scan_tool_version"),
                 "vci": _cell(row, "vci"), "bitrate": _cell(row, "bitrate"), "id_format": _cell(row, "id_format"),
                 "menu_path": _cell(row, "menu_path"), "sha256": None, "format": None, "frames": 0}
        if path.is_file():
            cap = read_capture(path)
            if cap["simulated"]:
                raise PackageError(f"sessions.csv line {i}: {rel} was recorded from the simulator; "
                                   "simulated frames are never evidence")
            entry.update(sha256=hashlib.sha256(path.read_bytes()).hexdigest(), format=cap["format"],
                         frames=len(cap["frames"]))
            frames[sid] = cap["frames"]
        else:
            report["warnings"].append(f"sessions.csv line {i}: capture {rel} not found; raw values must be "
                                      "typed in observations.csv")
        report["sessions"].append(entry)
    return sessions, frames


def read_ecus(staging: Path, report: dict, sessions: dict) -> list[dict]:
    out = []
    for i, row in enumerate(_rows(staging, "ecus.csv"), 2):
        where = f"ecus.csv line {i}"
        raw_id = _cell(row, "ecu_id")
        if not raw_id:
            continue
        ev = _evidence(row, where, report, sessions)
        if ev is None:
            continue
        req = parse_hex_id(_cell(row, "request_id"), field="request_id", where=where)
        rsp = parse_hex_id(_cell(row, "response_id"), field="response_id", where=where)
        ext = parse_bool(_cell(row, "is_extended"), field="is_extended", where=where)
        if ext is None and (req is not None or rsp is not None):
            ext = max(req or 0, rsp or 0) > 0x7FF
        proto = (_cell(row, "protocol") or "").lower()
        if proto and proto not in model.PROTOCOLS:
            mapped = model.PROTOCOL_ALIASES.get(proto)
            if mapped is None:
                report["warnings"].append(f"{where}: protocol '{proto}' is not a ProtocolType; left out")
            proto = mapped or ""
        out.append({
            "id": fix_id(raw_id), "name": _cell(row, "name"), "description": None,
            "request_id": req, "response_id": rsp, "is_extended": bool(ext),
            "target_address": parse_int(_cell(row, "target_address"), field="target_address", where=where),
            "source_address": parse_int(_cell(row, "source_address"), field="source_address", where=where),
            "protocols": [proto] if proto else [],
            "source": f"SavvyCAN capture (observed, listen only): {ev}",
        })
    return out


def _enum_rows(staging: Path, pid_id: str, where: str) -> list[dict]:
    path = staging / "enums" / f"{pid_id}.csv"
    if not path.is_file():
        raise PackageError(f"{where}: scaling_kind enumeration needs enums/{pid_id}.csv")
    out = []
    for row in read_csv(path):
        if _cell(row, "raw_value") is None or not _cell(row, "name"):
            continue
        out.append({"value": parse_int(_cell(row, "raw_value"), field="raw_value", where=path.name),
                    "name": _cell(row, "name")})
    return out


def _bit_rows(staging: Path, pid_id: str, where: str) -> list[dict]:
    path = staging / "bits" / f"{pid_id}.csv"
    if not path.is_file():
        raise PackageError(f"{where}: scaling_kind bitfield needs bits/{pid_id}.csv")
    return [{"bit": parse_int(_cell(r, "bit"), field="bit", where=path.name), "name": _cell(r, "name")}
            for r in read_csv(path) if _cell(r, "bit") is not None and _cell(r, "name")]


def read_data_items(staging: Path, report: dict, sessions: dict, frames: dict, ecu_lookup: dict) -> list[dict]:
    """``pids.json`` records, with scale/offset fitted or checked against observations.csv."""
    readings: dict[str, list[dict]] = {}
    for i, row in enumerate(_rows(staging, "observations.csv"), 2):
        pid_id = _cell(row, "pid_id")
        if pid_id:
            readings.setdefault(pid_id, []).append(dict(row, _line=i))
    out = []
    for i, row in enumerate(_rows(staging, "data_items.csv"), 2):
        where = f"data_items.csv line {i}"
        raw_id = _cell(row, "pid_id")
        if not raw_id:
            continue
        ev = _evidence(row, where, report, sessions)
        if ev is None:
            continue
        pid_id = fix_id(raw_id)
        ecu_id = fix_id(_cell(row, "ecu_id")) if _cell(row, "ecu_id") else None
        service = parse_int(_cell(row, "service"), field="service", where=where)
        ident = parse_int(_cell(row, "identifier"), field="identifier", where=where)
        start = parse_int(_cell(row, "byte_start"), field="byte_start", where=where)
        length = parse_int(_cell(row, "byte_length"), field="byte_length", where=where)
        signed = parse_bool(_cell(row, "signed"), field="signed", where=where)
        order = _byte_order(_cell(row, "byte_order"), where)
        kind = (_cell(row, "scaling_kind") or "linear").lower()
        if kind not in model.PID_SCALING_KINDS:
            raise PackageError(f"{where}: scaling_kind '{kind}' must be one of {', '.join(model.PID_SCALING_KINDS)}")
        scaling_source = _cell(row, "scaling_source")
        scale = _number(_cell(row, "scale"), "scale", where)
        offset = _number(_cell(row, "offset"), "offset", where)
        unit = _cell(row, "unit")

        # Readings -> (raw, displayed, tolerance)
        points, shown = [], []
        for obs in readings.get(raw_id, []):
            owhere = f"observations.csv line {obs['_line']}"
            raw = _reading_raw(obs, owhere, service, ident, start, length, signed, order, ecu_lookup.get(ecu_id),
                               frames, report)
            if raw is None:
                continue
            disp = _cell(obs, "displayed_value") or ""
            shown.append((raw, disp, owhere))
            if kind == "linear":
                try:
                    y = float(disp)
                except ValueError:
                    report["rejected"].append(f"{owhere}: displayed_value '{disp}' is not a number; reading skipped")
                    continue
                points.append((raw, y, 0.5 * 10 ** -_decimals(disp) + 1e-9 * max(1.0, abs(y))))

        enum_values, bits = [], []
        how = None
        if kind == "linear":
            if (scaling_source or "").lower() == "observations":
                fit = fit_linear(points)
                if fit is None:
                    report["warnings"].append(
                        f"{where}: '{raw_id}' needs readings at two or more different raw values that one line fits; "
                        "scale and offset left null")
                    scale = offset = None
                else:
                    scale, offset = fit
                    how = f"scale {scale} and offset {offset} fitted from {len(points)} reading(s)"
            elif scaling_source:
                if scale is None:
                    report["warnings"].append(f"{where}: '{raw_id}' cites {scaling_source} but gives no scale")
                    offset = None
                else:
                    offset = 0 if offset is None else offset
                    bad = [(x, y) for x, y, tol in points if abs(scale * x + offset - y) > tol]
                    if bad:
                        report["rejected"].append(
                            f"{where}: '{raw_id}' scale {scale} / offset {offset} from {scaling_source} does not "
                            f"match reading(s) raw {bad[0][0]} shown {bad[0][1]}; row skipped")
                        continue
                    how = f"scaling from {scaling_source}" + (f", checked against {len(points)} reading(s)"
                                                              if points else ", no readings to check it")
            else:
                if scale is not None:
                    report["warnings"].append(f"{where}: '{raw_id}' has a scale but no scaling_source; left null")
                scale = offset = None
        else:
            scale = offset = None
            if kind == "enumeration":
                enum_values = _enum_rows(staging, raw_id, where)
                names = {e["value"]: e["name"] for e in enum_values}
                for raw, disp, owhere in shown:
                    if raw in names and names[raw] != disp:
                        report["warnings"].append(f"{owhere}: raw {raw} is '{names[raw]}' in enums/{raw_id}.csv but "
                                                  f"the tool showed '{disp}'")
            elif kind == "bitfield":
                bits = _bit_rows(staging, raw_id, where)
        src = f"SavvyCAN capture (observed, listen only): {ev}"
        if how:
            src += f"; {how}"
        out.append({
            "id": pid_id, "name": _cell(row, "name_on_tool"), "description": None, "unit": unit,
            "scaling_kind": kind, "scale": scale, "offset": offset, "enum_values": enum_values, "bits": bits,
            "source": src, "ecu_id": ecu_id, "service": service, "identifier": ident, "byte_offset": start,
            "bit_offset": None, "bit_length": 8 * length if length else None, "is_signed": signed,
            "byte_order": order,
        })
    return out


def _reading_raw(obs, where, service, ident, start, length, signed, order, ecu, frames, report):
    raw_hex = (_cell(obs, "raw_hex") or "").replace(" ", "")
    if raw_hex:
        try:
            return raw_value(bytes.fromhex(raw_hex), signed=bool(signed), little=order == "little_endian")
        except ValueError:
            report["rejected"].append(f"{where}: raw_hex '{raw_hex}' is not hex; reading skipped")
            return None
    sid = _cell(obs, "session_id")
    if None in (service, ident, start, length) or ecu is None or ecu.get("response_id") is None:
        report["rejected"].append(f"{where}: no raw_hex, and the data item or its ECU lacks the service, identifier, "
                                  "byte position or response id needed to read it from the capture; reading skipped")
        return None
    if sid not in frames:
        report["rejected"].append(f"{where}: no raw_hex and no capture for session '{sid}'; reading skipped")
        return None
    t = float(_cell(obs, "time_s") or "nan")
    best = None
    for mt, payload in isotp_messages(frames[sid], ecu["response_id"]):
        chunk = value_bytes(payload, service, ident, start, length)
        if chunk is None or not abs(mt - t) <= MATCH_WINDOW_S:
            continue
        if best is None or abs(mt - t) < abs(best[0] - t):
            best = (mt, chunk)
    if best is None:
        report["rejected"].append(f"{where}: no response from 0x{ecu['response_id']:X} to service 0x{service:02X} "
                                  f"id 0x{ident:X} within {MATCH_WINDOW_S} s of {t}; reading skipped")
        return None
    return raw_value(best[1], signed=bool(signed), little=order == "little_endian")


def read_dtcs(staging: Path, report: dict, sessions: dict) -> list[dict]:
    out = []
    for i, row in enumerate(_rows(staging, "dtcs.csv"), 2):
        where = f"dtcs.csv line {i}"
        code = _cell(row, "display_code")
        if not code:
            continue
        ev = _evidence(row, where, report, sessions)
        if ev is None:
            continue
        out.append({"display_code": code, "numeric_code": _cell(row, "numeric_code_hex"),
                    "description": _cell(row, "description_on_tool"), "system": _cell(row, "system"),
                    "severity": _cell(row, "severity_on_tool"), "spn": None, "fmi": None, "protocol": None,
                    "source": f"Scan tool screen, SavvyCAN capture (observed): {ev}"})
    return out


def read_services(staging: Path, report: dict, sessions: dict) -> list[dict]:
    out, seen = [], set()
    for i, row in enumerate(_rows(staging, "services.csv"), 2):
        where = f"services.csv line {i}"
        service_id = _cell(row, "service_id")
        if not service_id:
            continue
        ev = _evidence(row, where, report, sessions)
        if ev is None:
            continue
        changing = parse_bool(_cell(row, "is_state_changing"), field="is_state_changing", where=where)
        refs = [r.strip() for r in re.split(r"[;|]", _cell(row, "safety_warning_refs") or "") if r.strip()]
        cap = _cell(row, "required_capability")
        if changing and not cap and service_id.lower().startswith("uds.0x"):
            cap = SERVICE_CAPABILITY.get(int(service_id[6:], 16))
        ecu_id = _cell(row, "ecu_id")
        base = fix_id(f"{ecu_id}.{service_id}" if ecu_id else service_id)
        rid, n = base, 2
        while rid in seen:
            rid, n = f"{base}-{n}", n + 1
        seen.add(rid)
        desc = []
        if ecu_id:
            desc.append(f"Sent to ECU {ecu_id}.")
        if _cell(row, "request_hex"):
            desc.append(f"Request seen on the bus: {_cell(row, 'request_hex')}.")
        out.append({"id": rid, "name": _cell(row, "name") or service_id, "description": " ".join(desc) or None,
                    "service_id": service_id, "is_state_changing": bool(changing),
                    "required_capability": cap if changing else None, "safety_warning_refs": refs, "parameters": [],
                    "source": f"SavvyCAN capture (observed): {ev}"})
    return out


def read_vehicles(staging: Path, report: dict, default_region: str | None) -> list[dict]:
    out = []
    for i, row in enumerate(_rows(staging, "vehicles.csv"), 2):
        where = f"vehicles.csv line {i}"
        make, mdl = _cell(row, "make"), _cell(row, "model")
        if not make or not mdl:
            continue
        region = (_cell(row, "region") or default_region or "").lower()
        if region not in model.REGIONS:
            raise PackageError(f"{where}: region '{region}' must be one of {', '.join(model.REGIONS)} "
                               "(it may be left blank only when the package matches a single region)")
        # vin_last8 stays in the staging folder: vehicles.json has no VIN field and never gets one.
        out.append({"year": parse_int(_cell(row, "year"), field="year", where=where), "make": make, "model": mdl,
                    "region": region, "engine": _cell(row, "engine"),
                    "ecu_ids": [fix_id(e.strip()) for e in (_cell(row, "ecu_ids") or "").split(";") if e.strip()],
                    "source": f"Vehicle on which the SavvyCAN capture was recorded ({_cell(row, 'vehicle_ref')})"})
    return out


ONBOARD_FIELDS = {"actuators.json": ("did", "routine_id"), "resets.json": ("reset_type", "routine_id", "did", "data_hex")}


def read_onboard_tests(staging: Path, report: dict, sessions: dict) -> list[dict]:
    """onboard_tests.csv: identifiers for existing actuators.json / resets.json records."""
    out = []
    for i, row in enumerate(_rows(staging, "onboard_tests.csv"), 2):
        where = f"onboard_tests.csv line {i}"
        file = _cell(row, "file")
        rec_id = _cell(row, "record_id")
        if not file or not rec_id:
            continue
        file = file if file.endswith(".json") else f"{file}.json"
        if file not in ONBOARD_FIELDS:
            raise PackageError(f"{where}: file '{file}' must be actuators or resets")
        ev = _evidence(row, where, report, sessions)
        if ev is None:
            continue
        values = {}
        for key in ONBOARD_FIELDS[file]:
            text = _cell(row, key)
            if text is None:
                continue
            values[key] = " ".join(text.replace(",", " ").split()).upper() if key == "data_hex" else \
                parse_int(text, field=key, where=where)
        if _cell(row, "ecu_id"):
            values["ecu_id"] = fix_id(_cell(row, "ecu_id"))
        if not values:
            continue
        out.append({"file": file, "id": rec_id, "values": values, "evidence": ev, "where": where})
    return out


# --------------------------------------------------------------------------------------------- merging


def _empty(value) -> bool:
    return value is None or value == [] or value == ""


def _merge_record(existing: dict, new: dict, *, key_label: str, overwrite: bool, report: dict,
                  skip=("source", "id", "display_code")) -> bool:
    """Fill ``existing`` from ``new``. Returns True when something changed."""
    changed = False
    for key, value in new.items():
        if key in skip or _empty(value):
            continue
        old = existing.get(key)
        if _empty(old):
            existing[key] = value
            changed = True
        elif key == "protocols":
            union = list(dict.fromkeys(list(old) + list(value)))
            if union != old:
                existing[key], changed = union, True
        elif old != value:
            if overwrite:
                report["conflicts"].append(f"{key_label}.{key}: {old!r} replaced by capture value {value!r}")
                existing[key], changed = value, True
            else:
                report["conflicts"].append(f"{key_label}.{key}: tree has {old!r}, capture says {value!r}; kept the "
                                           "tree value (use --overwrite to replace)")
    if changed and new.get("source") and new["source"] not in (existing.get("source") or ""):
        existing["source"] = f"{existing['source']} || {new['source']}" if existing.get("source") else new["source"]
    return changed


def _merge_list(existing: list[dict], new: list[dict], key: str, label: str, *, overwrite: bool, report: dict,
                fold=lambda v: v) -> dict:
    index = {fold(r.get(key)): r for r in existing}
    added = updated = 0
    for rec in new:
        cur = index.get(fold(rec[key]))
        if cur is None:
            existing.append(rec)
            index[fold(rec[key])] = rec
            added += 1
        elif _merge_record(cur, rec, key_label=f"{label} '{rec[key]}'", overwrite=overwrite, report=report):
            updated += 1
    return {"added": added, "updated": updated}


def _new_tree(staging: Path, out: Path) -> None:
    pkg = _read_json(staging / "package.json", None)
    if not isinstance(pkg, dict) or not pkg.get("id"):
        raise PackageError(f"{staging}: package.json needs an id to start a new tree (or pass --into)")
    regions = [r.lower() for r in pkg.get("regions") or []]
    bad = [r for r in regions if r not in model.REGIONS]
    if bad or not regions:
        raise PackageError(f"package.json: regions must be one or more of {', '.join(model.REGIONS)}")
    protocols = [p for p in (pkg.get("protocols") or []) if p in model.PROTOCOLS]
    out.mkdir(parents=True, exist_ok=True)
    if (out / model.MANIFEST_NAME).exists():
        raise PackageError(f"'{out}' already holds a tree; use --into to update it")
    manifest = {
        "format_version": model.SCHEMA_FORMAT_VERSION, "id": pkg["id"], "name": pkg.get("name") or pkg["id"],
        "version": pkg.get("version") or "0.1.0", "engine_api_min": model.ENGINE_API_MIN,
        "engine_api_max": model.ENGINE_API_MAX, "tier": 0,
        "match": {"makes": [pkg["make"]] if pkg.get("make") else [], "year_min": pkg.get("year_min"),
                  "year_max": pkg.get("year_max"), "regions": regions, "protocols": protocols, "ecu_ids": []},
        "priority": 10, "capabilities": [], "files": [],
        "source": "Bus captures recorded with SavvyCAN (listen only) while an aftermarket scan tool was in use",
        "coverage_note": (pkg.get("notes") or "") + " Values are observed on one or more vehicles, not taken from an "
                         "OEM manual; check them against the manufacturer's procedure. TODO: needs spec from manual "
                         "for anything not captured.",
    }
    (out / model.MANIFEST_NAME).write_bytes(json_bytes(manifest))
    for name in model.TOP_LEVEL_JSON:
        (out / name).write_bytes(json_bytes([]))


def import_savvycan(staging: Path, *, into: Path | None = None, out: Path | None = None, overwrite: bool = False,
                    add_missing_ecus: bool = False) -> dict:
    """Add a SavvyCAN staging folder to a source tree. Returns the report (also written to import_report.json)."""
    if (into is None) == (out is None):
        raise PackageError("give exactly one of --into (update a tree) or --out (new tree from package.json)")
    if not staging.is_dir():
        raise PackageError(f"'{staging}' is not a folder")
    tree = into or out
    if out is not None:
        _new_tree(staging, out)
    manifest_path = tree / model.MANIFEST_NAME
    if not manifest_path.is_file():
        raise PackageError(f"'{tree}' is not a source tree (no {model.MANIFEST_NAME})")
    manifest = _read_json(manifest_path, {})
    report = {"kind": "import-savvycan", "staging": staging.name, "sessions": [], "summary": {}, "conflicts": [],
              "rejected": [], "warnings": [], "errors": []}

    sessions, frames = read_sessions(staging, report)
    ecus = _read_json(tree / "ecus.json", [])
    new_ecus = read_ecus(staging, report, sessions)
    for new in new_ecus:
        old = next((e for e in ecus if e.get("id") == new["id"]), None)
        # An unaddressed ECU's is_extended is only the default, not a value to defend.
        if old is not None and old.get("request_id") is None and old.get("response_id") is None:
            old["is_extended"] = new["is_extended"]
    report["summary"]["ecus.json"] = _merge_list(ecus, new_ecus, "id", "ECU", overwrite=overwrite, report=report)
    lookup = {e["id"]: e for e in ecus}

    pids = _read_json(tree / "pids.json", [])
    new_pids = read_data_items(staging, report, sessions, frames, lookup)
    dtcs = _read_json(tree / "dtcs.json", [])
    new_dtcs = read_dtcs(staging, report, sessions)
    services = _read_json(tree / "services.json", [])
    new_services = read_services(staging, report, sessions)
    vehicles = _read_json(tree / "vehicles.json", [])
    regions = (manifest.get("match") or {}).get("regions") or []
    new_vehicles = read_vehicles(staging, report, regions[0] if len(regions) == 1 else None)
    onboard = read_onboard_tests(staging, report, sessions)

    referenced = {p["ecu_id"] for p in new_pids if p.get("ecu_id")} | \
                 {e for v in new_vehicles for e in v["ecu_ids"]} | \
                 {t["values"]["ecu_id"] for t in onboard if "ecu_id" in t["values"]}
    missing = sorted(referenced - set(lookup))
    if missing and add_missing_ecus:
        for eid in missing:
            rec = {"id": eid, "name": None, "description": None, "request_id": None, "response_id": None,
                   "is_extended": False, "target_address": None, "source_address": None, "protocols": [],
                   "source": "added by import-savvycan: referenced by a data item, vehicle or onboard test; "
                             "addressing TODO: needs spec from manual"}
            ecus.append(rec)
            lookup[eid] = rec
        report["summary"]["ecus.json"]["added"] += len(missing)
    elif missing:
        report["warnings"].append("ECU id(s) referenced but not in ecus.csv or the tree: " + ", ".join(missing) +
                                  " (add them to ecus.csv, or pass --add-missing-ecus)")

    report["summary"]["pids.json"] = _merge_list(pids, new_pids, "id", "PID", overwrite=overwrite, report=report)
    report["summary"]["dtcs.json"] = _merge_list(dtcs, new_dtcs, "display_code", "DTC", overwrite=overwrite,
                                                 report=report, fold=lambda v: (v or "").upper())
    report["summary"]["services.json"] = _merge_list(services, new_services, "id", "service", overwrite=overwrite,
                                                     report=report)
    vkey = lambda v: (v.get("year"), (v.get("make") or "").lower(), (v.get("model") or "").lower(),  # noqa: E731
                      (v.get("engine") or "").lower())
    known_vehicles = {vkey(v) for v in vehicles}
    fresh = [v for v in new_vehicles if vkey(v) not in known_vehicles]
    vehicles.extend(fresh)
    report["summary"]["vehicles.json"] = {"added": len(fresh), "updated": 0}
    makes = {m.lower() for m in (manifest.get("match") or {}).get("makes") or []}
    for v in fresh:
        if makes and v["make"].lower() not in makes:
            report["warnings"].append(f"vehicle make '{v['make']}' is not in the manifest's match.makes; the app will "
                                      "not pick this package for it")

    ecus.sort(key=lambda e: str(e.get("id")))
    pids.sort(key=lambda p: str(p.get("id")))
    for name, data in (("ecus.json", ecus), ("pids.json", pids), ("dtcs.json", dtcs), ("services.json", services),
                       ("vehicles.json", vehicles)):
        (tree / name).write_bytes(json_bytes(data))

    _apply_onboard(tree, onboard, overwrite=overwrite, report=report)

    # Manifest: capabilities the new content needs, the content tier, and one source note per staging folder.
    manifest = _read_json(manifest_path, {})
    caps = list(manifest.get("capabilities") or [])
    wanted = []
    if dtcs:
        wanted.append("read_dtc")
    if any(p.get("unit") for p in pids):
        wanted.append("live_data")
    wanted += [s["required_capability"] for s in services if s.get("required_capability")]
    for cap in wanted:
        if cap not in caps:
            caps.append(cap)
    manifest["capabilities"] = caps
    has_procedures = (tree / "procedures").is_dir() and any((tree / "procedures").glob("*.json"))
    tier = source.compute_tier(pids, ecus)
    if tier == 2 and (services or has_procedures):
        tier = 3
    manifest["tier"] = max(int(manifest.get("tier") or 0), tier)
    note = f"SavvyCAN bus captures (listen only), staging '{staging.name}': observed values, see import_report.json"
    if note not in (manifest.get("source") or ""):
        manifest["source"] = f"{manifest['source']}; {note}" if manifest.get("source") else note
    manifest["files"] = []
    manifest_path.write_bytes(json_bytes(manifest))

    _, _, errors, warnings = check_source(tree)
    report["errors"] = errors
    report["warnings"] += warnings
    _write_report(tree, "savvycan", staging.name, report)
    return report


def _apply_onboard(tree: Path, onboard: list[dict], *, overwrite: bool, report: dict) -> None:
    for file in ONBOARD_FIELDS:
        rows = [r for r in onboard if r["file"] == file]
        if not rows:
            continue
        records = _read_json(tree / file, [])
        index = {r.get("id"): r for r in records}
        updated = 0
        for row in rows:
            rec = index.get(row["id"])
            if rec is None:
                report["rejected"].append(f"{row['where']}: {file} has no record '{row['id']}'; row skipped")
                continue
            values = dict(row["values"])
            if rec.get("method") == "io_control":
                values.pop("routine_id", None)
            elif rec.get("method") == "routine" and file == "actuators.json":
                values.pop("did", None)
            new = dict(values, source=f"identifier from SavvyCAN capture (observed): {row['evidence']}")
            if _merge_record(rec, new, key_label=f"{file} '{row['id']}'", overwrite=overwrite, report=report):
                # The record now mixes the original source with a bus observation: the weaker label wins.
                if rec.get("confidence") in ("source", "derived"):
                    rec["confidence"] = "observed"
                updated += 1
        (tree / file).write_bytes(json_bytes(records))
        report["summary"][file] = {"added": 0, "updated": updated}


def _write_report(tree: Path, key: str, name: str, report: dict) -> None:
    path = tree / "import_report.json"
    current = _read_json(path, {})
    if not isinstance(current, dict):
        current = {"previous": current}
    bucket = current.setdefault(f"{key}_imports", {})
    bucket[name] = {k: v for k, v in report.items() if k != "kind"}
    path.write_bytes(json_bytes(current))


# --------------------------------------------------------------------------------------------- DBC


def import_dbc(paths: list[Path], into: Path, *, network_id: str | None = None, platform: str | None = None,
               transmitters: dict[str, str] | None = None, confidence: str = "observed",
               overwrite: bool = False) -> dict:
    """Add the messages of DBC/KCD files to ``signals.json`` in ``into``."""
    if confidence not in ("observed", "unverified"):
        raise PackageError("DBC data is community or capture data: confidence must be observed or unverified")
    ecus = _read_json(into / "ecus.json", [])
    ecu_ids = {e.get("id") for e in ecus}
    transmitters = transmitters or {}
    current = _read_json(into / "signals.json", [])
    taken = {m.get("id") for m in current}
    by_can = {(m.get("can_id"), bool(m.get("is_extended")), tuple(m.get("platforms") or [])): m for m in current}
    report = {"kind": "import-dbc", "files": {}, "summary": {}, "conflicts": [], "rejected": [], "warnings": [],
              "errors": []}
    fresh: list[dict] = []
    for path in paths:
        text = path.read_text(encoding="utf-8", errors="replace")
        recs = canid.parse_kcd(text) if path.suffix.lower() == ".kcd" else canid.parse_dbc(text)
        report["files"][path.name] = {"messages": len(recs),
                                      "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
        stem = re.sub(r"[^a-z0-9]+", "-", path.stem.lower()).strip("-")[:30] or "dbc"
        for rec in recs:
            msg = _dbc_message(rec, stem=stem, path=path, network_id=network_id, platform=platform,
                               transmitters=transmitters, ecu_ids=ecu_ids, confidence=confidence, report=report)
            if msg is None:
                continue
            key = (msg["can_id"], msg["is_extended"], tuple(msg["platforms"]))
            if key in by_can:
                old = by_can[key]
                if overwrite:
                    msg["id"] = old["id"]
                    fresh.append(msg)
                else:
                    report["conflicts"].append(f"message 0x{msg['can_id']:X} ({msg['name']}) is already in "
                                               f"signals.json as '{old['id']}'; kept (use --overwrite to replace)")
                continue
            base, n = msg["id"], 2
            while msg["id"] in taken:
                msg["id"], n = f"{base}-{n}", n + 1
            taken.add(msg["id"])
            by_can[key] = msg
            fresh.append(msg)
    report["summary"] = _write_sections(into, {"signals.json": fresh}, add_ecus=[])
    _, _, errors, warnings = check_source(into)
    report["errors"], report["warnings"] = errors, report["warnings"] + warnings
    _write_report(into, "dbc", ",".join(sorted(report["files"])), report)
    return report


def _dbc_message(rec, *, stem, path, network_id, platform, transmitters, ecu_ids, confidence, report):
    can_id = rec["can_id"]
    ext = bool(rec.get("is_extended")) or can_id > 0x7FF
    if can_id > 0x1FFFFFFF:
        report["rejected"].append(f"{path.name}: id 0x{can_id:X} does not fit 29 bits; skipped")
        return None
    length = rec.get("length_bytes")
    seen, signals = set(), []
    for s in rec.get("signals", []):
        if not s.get("name") or s["name"] in seen or not (1 <= s["bit_length"] <= 64 and 0 <= s["start_bit"] < 512):
            continue
        seen.add(s["name"])
        signals.append(s)
    desc = [rec.get("description") or ""]
    if isinstance(length, int):
        bits = length * 8
        inside = [s for s in signals if (s["start_bit"] + s["bit_length"] <= bits if s["byte_order"] == "little_endian"
                                         else s["start_bit"] < bits)]
        if len(inside) != len(signals):
            desc.append(f"The file gives length {length} bytes, but its signals reach past that; length left unset.")
            length = None
    node = rec.get("transmitter")
    ecu = transmitters.get(node) if node else None
    if ecu is None and node in ecu_ids:
        ecu = node
    if node and ecu is None:
        desc.append(f"Sent by {node}.")
    if ecu is not None and ecu not in ecu_ids:
        report["warnings"].append(f"--transmitter maps {node} to '{ecu}', which is not in ecus.json; left null")
        ecu = None
    return {"id": fix_id(f"{stem}-{can_id:x}"), "name": rec.get("name"),
            "description": " ".join(d for d in desc if d) or None, "can_id": can_id, "is_extended": ext,
            "length_bytes": length if isinstance(length, int) and 0 <= length <= 64 else None,
            "cycle_time_ms": rec.get("cycle_time_ms"), "network_id": network_id, "transmitter_ecu_id": ecu,
            "signals": signals, "platforms": [platform] if platform else [], "confidence": confidence,
            "source": f"{path.name} (DBC/KCD, community or capture-decoded)"}


# --------------------------------------------------------------------------------------------- gaps


def gaps(tree: Path, *, find: str | None = None) -> dict:
    """What a tree is missing that a bus capture can supply."""
    needle = (find or "").lower()

    def hit(*texts) -> bool:
        return not needle or any(needle in (t or "").lower() for t in texts)

    ecus = _read_json(tree / "ecus.json", [])
    pids = _read_json(tree / "pids.json", [])
    out = {"tree": str(tree), "ecus_unaddressed": [], "pids_no_unit": [], "pids_no_request": [],
           "actuators_no_identifier": [], "resets_no_identifier": []}
    for e in ecus:
        if e.get("request_id") is None and e.get("source_address") is None and hit(e.get("id"), e.get("name")):
            out["ecus_unaddressed"].append({"id": e.get("id"), "name": e.get("name")})
    for p in pids:
        if not hit(p.get("id"), p.get("name")):
            continue
        row = {"id": p.get("id"), "name": p.get("name"), "ecu_id": p.get("ecu_id"), "service": p.get("service"),
               "identifier": p.get("identifier")}
        if not p.get("unit"):
            out["pids_no_unit"].append(row)
        if p.get("service") is None or p.get("identifier") is None or p.get("ecu_id") is None:
            out["pids_no_request"].append(row)
    for rec in _read_json(tree / "actuators.json", []):
        need = "did" if rec.get("method", "io_control") == "io_control" else "routine_id"
        if rec.get(need) is None and hit(rec.get("id"), rec.get("name")):
            out["actuators_no_identifier"].append({"id": rec.get("id"), "name": rec.get("name"),
                                                   "ecu_id": rec.get("ecu_id"), "needs": need})
    for rec in _read_json(tree / "resets.json", []):
        method = rec.get("method", "procedure")
        need = {"ecu_reset": "reset_type", "routine": "routine_id", "did_write": "did"}.get(method)
        if need and rec.get(need) is None and hit(rec.get("id"), rec.get("name")):
            out["resets_no_identifier"].append({"id": rec.get("id"), "name": rec.get("name"),
                                                "ecu_id": rec.get("ecu_id"), "needs": need})
    return out


def write_gap_staging(report: dict, template: Path, staging: Path) -> None:
    """Copy the SavvyCAN template to ``staging`` and pre-fill ecus.csv, data_items.csv and onboard_tests.csv with
    the gap rows (ids and names only; every value and the evidence are still to be captured)."""
    if staging.exists() and any(staging.iterdir()):
        raise PackageError(f"'{staging}' is not empty; pick a new folder")
    staging.mkdir(parents=True, exist_ok=True)
    for path in template.rglob("*"):
        rel = path.relative_to(template)
        if rel.parts and rel.parts[0] == "_example":
            continue
        target = staging / rel
        if path.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        else:
            target.write_bytes(path.read_bytes())

    def append(name, rows):
        if not rows:
            return
        path = staging / name
        with path.open("a", encoding="utf-8", newline="") as handle:
            csv.writer(handle).writerows(rows)

    append("ecus.csv", [[e["id"], e["name"] or "", "", "", "", "", "", "", ""] for e in report["ecus_unaddressed"]])
    append("data_items.csv", [[p["id"], p["ecu_id"] or "", "" if p["service"] is None else f"0x{p['service']:02X}",
                               "" if p["identifier"] is None else f"0x{p['identifier']:X}", p["name"] or "",
                               "", "", "", "", "", "", "", "", "", ""]
                              for p in {r["id"]: r for r in report["pids_no_unit"] + report["pids_no_request"]}.values()])
    append("onboard_tests.csv", [["actuators", a["id"], a["ecu_id"] or "", "", "", "", "", "", ""]
                                 for a in report["actuators_no_identifier"]]
           + [["resets", r["id"], r["ecu_id"] or "", "", "", "", "", "", ""] for r in report["resets_no_identifier"]])
