from __future__ import annotations

import json
from pathlib import Path

from oem_packager import vendor_tools as vt

from .helpers import write_json


def test_parse_linear_accepts_plain_equations_only():
    assert vt.parse_linear("X") == (1.0, 0.0)
    assert vt.parse_linear("X*0.5") == (0.5, 0.0)
    assert vt.parse_linear("X/4") == (0.25, 0.0)
    assert vt.parse_linear("X*0.1-40") == (0.1, -40.0)
    assert vt.parse_linear("(X*5)/2") == (2.5, 0.0)
    assert vt.parse_linear("(X>>3)&1") is None
    assert vt.parse_linear("(X>127)?(X-256)/2:X/2") is None
    assert vt.parse_linear("X/0") is None


def test_canonical_codes_match_the_app_format():
    assert vt.j1939_code(110, 3) == "SPN 110 FMI 3"
    assert vt.j1939_code(None, 3) is None
    assert vt.j1587_code(128, 168, -1, 3) == "MID 128 PID 168 FMI 3"
    assert vt.j1587_code(128, -1, 151, 4) == "MID 128 SID 151 FMI 4"
    assert vt.j1587_code(128, None, None, 4) is None


def test_meanings_group_by_title_and_list_each_module():
    rows = [
        vt.Dtc(code="P0122", text="Low voltage. Circuit A text", title="Low voltage", label="Gen4", source="m1 p1"),
        vt.Dtc(code="P0122", text="Low voltage. Circuit B text", title="Low voltage", label="WTEC", source="m2 p9"),
        vt.Dtc(code="B1000", text="RAM error", label="BCM", source="a"),
        vt.Dtc(code="b1000", text="ECU failure", label="ABS", source="b"),
    ]
    g = vt._group_dtcs(rows)
    assert "different meanings" not in g["P0122"]["text"]
    assert "Gen4" in g["P0122"]["text"] and "WTEC" in g["P0122"]["text"]
    assert "2 different meanings" in g["B1000"]["text"]
    assert "RAM error [BCM]" in g["B1000"]["text"] and "ECU failure [ABS]" in g["B1000"]["text"]


def _tree(root: Path, pkg_id: str) -> Path:
    src = root / pkg_id
    write_json(src / "manifest.json", {
        "format_version": 1, "id": pkg_id, "name": pkg_id, "version": "0.4.0",
        "engine_api_min": "1.0.0", "engine_api_max": "1.9.0", "tier": 0,
        "match": {"makes": ["Eaton"], "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": [], "ecu_ids": []},
        "priority": 10, "capabilities": [], "files": [], "source": "synthetic", "coverage_note": "synthetic",
    })
    write_json(src / "dtcs.json", [{"display_code": "SPN 43 FMI 2", "numeric_code": None, "description": "Kept text",
                                    "system": None, "severity": None, "spn": 43, "fmi": 2, "protocol": "j1939",
                                    "source": "existing"},
                                   {"display_code": "SPN 50 FMI 4", "numeric_code": None, "description": None,
                                    "system": None, "severity": None, "spn": None, "fmi": None, "protocol": None,
                                    "source": "existing"}])
    for name in ("pids.json", "ecus.json", "services.json", "vehicles.json"):
        write_json(src / name, [])
    return src


def test_merge_keeps_existing_text_fills_empty_rows_and_validates(tmp_path: Path):
    src = _tree(tmp_path, "eaton")
    ex = vt.Extraction("Eaton ServiceRanger 3")
    ex.dtcs += [vt.Dtc(code="SPN 43 FMI 2", text="New text", source="sr3"),
                vt.Dtc(code="SPN 50 FMI 4", text="Filled text", spn=50, fmi=4, source="sr3"),
                vt.Dtc(code="Eaton FC 32", text="Eaton fault code 32", source="sr3")]
    ex.pids.append(vt.Pid(name="Output shaft speed", unit="rpm", scale=0.125, offset=0.0, source="sr3"))
    ex.ecus.append(vt.Ecu(key="TCM", name="TCM", source="sr3", request_id=0x18DA03F1, response_id=0x18DAF103))
    res = vt.merge_into_tree(src, tmp_path / "out", [ex])
    assert res["valid"] and res["new_version"] == "0.5.0" and res["tier"] == 2  # units + ECU request id
    dtcs = {d["display_code"]: d for d in json.loads((tmp_path / "out" / "dtcs.json").read_text(encoding="utf-8"))}
    assert dtcs["SPN 43 FMI 2"]["description"] == "Kept text"
    assert dtcs["SPN 50 FMI 4"]["description"] == "Filled text" and dtcs["SPN 50 FMI 4"]["spn"] == 50
    assert dtcs["Eaton FC 32"]["source"] == "sr3"
    ecus = json.loads((tmp_path / "out" / "ecus.json").read_text(encoding="utf-8"))
    assert ecus[0]["request_id"] == 0x18DA03F1 and ecus[0]["is_extended"] is True
    manifest = json.loads((tmp_path / "out" / "manifest.json").read_text(encoding="utf-8"))
    assert {"read_dtc", "live_data"} <= set(manifest["capabilities"])
    assert "write_data" not in manifest["capabilities"]


def test_cat_drops_column_interleaved_rows_and_lists_every_cid(tmp_path: Path):
    src = "https://catengine.info/x"
    write_json(tmp_path / "caterpillar-odx" / "caterpillar_dtcs.json", [
        {"mid": "036", "cid": 289, "cid_fmi": 4, "cid_description": "Fuel Pressure Sensor - Before Fuel Filter : Voltage Below Normal",
         "spn": 94, "spn_fmi": 4, "spn_description": "Engine Fuel Delivery Pressure : Voltage Below Normal",
         "procedure": "Troubleshooting, “Sensor Signal (Analog, Active) – Test”for details", "source_url": src},
        {"mid": "036", "cid": 460, "cid_fmi": 4, "cid_description": "Fuel Pressure Sensor - After Fuel Filter : Voltage Below Normal",
         "spn": 94, "spn_fmi": 4, "spn_description": "Engine Fuel Delivery Pressure : Voltage Below Normal",
         "procedure": "", "source_url": src},
        {"mid": "036", "cid": None, "cid_fmi": None, "cid_description": "", "spn": 289, "spn_fmi": 4,
         "spn_description": "Fuel Pressure Sensor : Voltage 94-4 Engine Fuel Below Normal Delivery Pressure", "procedure": "",
         "source_url": src},
    ])
    ex = vt.adapt_cat(tmp_path)
    codes = {d.code: d for d in ex.dtcs}
    assert set(codes) == {"SPN 94 FMI 4", "Cat CID 289 FMI 4", "Cat CID 460 FMI 4"}
    text = codes["SPN 94 FMI 4"].text
    assert "Cat CID 289-4" in text and "Cat CID 460-4" in text
    assert "” for" in text
    assert any("Dropped 1 column-interleaved" in n for n in ex.notes)
