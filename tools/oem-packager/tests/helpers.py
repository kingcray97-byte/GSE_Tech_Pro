"""Synthetic fixtures for the packager tests. Nothing here reads ``Reference/``."""

from __future__ import annotations

import json
from pathlib import Path

from oem_packager import model


def write_json(path: Path, obj) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(obj, indent=2) + "\n", encoding="utf-8")


def manifest(**overrides) -> dict:
    base = {
        "format_version": 1,
        "id": "synthetic.test",
        "name": "Synthetic test package",
        "version": "0.1.0",
        "engine_api_min": "1.0.0",
        "engine_api_max": "1.9.0",
        "tier": 0,
        "match": {
            "makes": ["Allison"],
            "year_min": None,
            "year_max": None,
            "regions": ["heavy_duty"],
            "protocols": ["j1939"],
            "ecu_ids": [],
        },
        "priority": 10,
        "capabilities": ["read_dtc"],
        "files": [],
        "source": "synthetic fixture",
        "coverage_note": "synthetic",
    }
    base.update(overrides)
    return base


def ecu(**overrides) -> dict:
    base = {
        "id": "TCM",
        "name": "Transmission control module",
        "description": None,
        "request_id": None,
        "response_id": None,
        "target_address": None,
        "source_address": None,
        "protocols": ["j1939"],
        "source": "synthetic",
    }
    base.update(overrides)
    return base


def dtc(code: str, description: str | None = "Synthetic description", **overrides) -> dict:
    base = {
        "display_code": code,
        "numeric_code": None,
        "description": description,
        "system": None,
        "severity": None,
        "spn": None,
        "fmi": None,
        "protocol": None,
        "source": "synthetic",
    }
    base.update(overrides)
    return base


def pid(pid_id: str, **overrides) -> dict:
    base = {
        "id": pid_id,
        "name": pid_id.upper(),
        "description": None,
        "unit": None,
        "scaling_kind": "linear",
        "scale": None,
        "offset": None,
        "enum_values": [],
        "bits": [],
        "source": "synthetic",
    }
    base.update(overrides)
    return base


def service(**overrides) -> dict:
    base = {
        "id": "read_dtc",
        "name": "Read DTCs",
        "description": None,
        "service_id": "uds.0x19",
        "is_state_changing": False,
        "required_capability": None,
        "safety_warning_refs": [],
        "parameters": [],
        "source": None,
    }
    base.update(overrides)
    return base


def valid_tree(root: Path, **manifest_overrides) -> Path:
    """A small, valid source tree. Returns the tree folder."""
    write_json(root / model.MANIFEST_NAME, manifest(**manifest_overrides))
    write_json(root / "ecus.json", [ecu()])
    write_json(root / "dtcs.json", [dtc("P0122", "Pedal Position Sensor Circuit Low Voltage")])
    write_json(root / "pids.json", [pid("dp_1941_trans_input_shaft_speed")])
    write_json(root / "services.json", [])
    write_json(root / "vehicles.json", [])
    return root