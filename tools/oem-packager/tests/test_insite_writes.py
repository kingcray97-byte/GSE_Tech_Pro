from __future__ import annotations

import json
from pathlib import Path

from oem_packager import insite_writes as iw

from .helpers import write_json

REPO = Path(__file__).resolve().parents[3]


def _dataset():
    return {
        "safety_gate": {"preconditions": ["Vehicle secured: parking brake applied, wheels chocked."]},
        "dids": [
            {"did": 261, "name": "Source Address", "kind": "coding", "datatype": "Integer", "data_length": 1,
             "sign": "U", "security_domain": "ADJUSTABLE_DOMAIN", "modules": [39]},
            {"did": 328, "name": "Charging_System_Test_Start", "kind": "actuator", "datatype": "Enumeration",
             "data_length": 1, "enum_values": [{"value": 0, "label": "None"}]},
            {"did": 28213, "name": "AFT_Soot_Fill_Monitor_Ash_Since_Last_Reset", "kind": "reset",
             "datatype": "Floating Point", "data_length": 4, "security_domain": "UNIVERSAL_DOMAIN"},
            {"did": 256, "name": "Main Bearing Temperature", "kind": "measurement"},
        ],
        "services": [
            {"sid": "0x2E", "did": 261, "state_changing": True},
            {"sid": "0x2E", "did": 328, "state_changing": True},
            {"sid": "0x11", "subfunction": "0x01", "name": "Hard reset", "state_changing": True, "id": "uds.0x11.0x01"},
        ],
    }


def test_records_are_documentation_only_and_flag_security_and_emissions():
    coding, actuators, resets, stats = iw.build_write_records(_dataset(), {39: "insite_module_39"})
    assert [c["id"] for c in coding] == ["insite_did_0105"]
    assert coding[0]["did"] == 261 and coding[0]["fields"] == [] and coding[0]["ecu_id"] == "insite_module_39"
    assert coding[0]["requires_security_access"] is True
    assert actuators[0]["did"] is None and actuators[0]["routine_id"] is None
    assert "0x0148" in actuators[0]["description"] and actuators[0]["preconditions"]
    soot = next(r for r in resets if r["id"] == "insite_did_6e35")
    assert soot["did"] is None and "Emissions-related" in soot["description"]
    hard = next(r for r in resets if r["method"] == "ecu_reset")
    assert hard["reset_type"] is None
    assert stats["emissions_related"] == 1 and stats["coding"] == 1


def test_every_safety_ref_exists_in_the_shared_catalogue():
    catalogue = {w["id"] for w in json.loads((REPO / "data" / "troubleshooting" / "safety_warnings.json")
                                             .read_text(encoding="utf-8"))}
    assert set(iw.ACTUATOR_REFS) <= catalogue and set(iw.SAFETY_REFS) <= catalogue


def test_merge_writes_builds_a_valid_format_2_package(tmp_path: Path):
    src = tmp_path / "cummins"
    write_json(src / "manifest.json", {
        "format_version": 1, "id": "cummins", "name": "Cummins Engines", "version": "0.5.0",
        "engine_api_min": "1.0.0", "engine_api_max": "1.9.0", "tier": 1,
        "match": {"makes": ["Cummins"], "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": [], "ecu_ids": []},
        "priority": 10, "capabilities": ["read_dtc", "live_data"], "files": [], "source": "synthetic",
        "coverage_note": "synthetic",
    })
    write_json(src / "ecus.json", [{"id": "insite_module_39", "name": "Signature/ISX", "description": None,
                                    "request_id": None, "response_id": None, "target_address": None,
                                    "source_address": None, "protocols": [], "source": "synthetic"}])
    for name in ("dtcs.json", "pids.json", "services.json", "vehicles.json"):
        write_json(src / name, [])
    write_json(src / "procedures" / "p1.json", {"id": "p1", "name": "DPF restriction", "steps": [],
                                                 "safety_warning_refs": [], "source": "synthetic"})
    ext = tmp_path / "insite"
    write_json(ext / "dataset.json", _dataset())
    res = iw.merge_writes(ext, src, tmp_path / "out")
    assert res["valid"] and res["new_version"] == "0.6.0" and res["procedures_given_safety_warnings"] == 1
    out = tmp_path / "out"
    manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["format_version"] == 2
    assert {"ecu_coding", "actuator_test", "reset_services"} <= set(manifest["capabilities"])
    proc = json.loads((out / "procedures" / "p1.json").read_text(encoding="utf-8"))
    assert proc["safety_warning_refs"] == iw.SAFETY_REFS
