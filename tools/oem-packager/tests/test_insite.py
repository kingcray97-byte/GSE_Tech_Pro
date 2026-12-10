"""Synthetic tests for the Cummins INSITE merge. Nothing here reads the real extraction."""

from __future__ import annotations

import json
from pathlib import Path

from oem_packager import insite

from .helpers import write_json


def _fis(code, title, spn=None, fmi=None, lamp=None, page=None, manual="ISX15 CM2350 (FIS1)", sections=None,
         reason=...):
    return {
        "code": code, "title": title, "spn": spn, "fmi": fmi, "lamp": lamp, "manual": manual, "fis_id": "FIS1",
        "reason": title if reason is ... else reason, "sections": sections if sections is not None else {"Circuit Description": f"circuit text for {title}"},
        "source_file": page or f"1-fc{code}.htm",
    }


def test_spn_row_uses_only_pages_with_that_spn_and_lists_other_codes():
    fis = [
        _fis("111", "ECM Critical Internal Failure", "629", "12", "Red"),
        _fis("343", "ECM Warning Internal Hardware Failure", "629", "12", "Amber"),
        _fis("111", "Aftertreatment SCR Outlet Temperature Sensor", "4363", "10/10", "Amber", manual="CM2150 (FIS2)"),
    ]
    rows, stats = insite.build_dtcs(fis)
    by = {r["display_code"]: r for r in rows}
    spn = by["SPN 629 FMI 12"]
    assert spn["numeric_code"] in ("111", "343") and spn["spn"] == 629 and spn["fmi"] == 12
    assert "ECM" in spn["description"].split("\n\n")[1]
    assert "Aftertreatment" not in spn["description"]
    # "10/10" is J1939 FMI / J1587 FMI: the first number is used.
    assert by["SPN 4363 FMI 10"]["fmi"] == 10


def test_code_with_several_meanings_lists_them_and_claims_no_spn():
    fis = [
        _fis("111", "ECM Critical Internal Failure", "629", "12", "Red"),
        _fis("111", "ECM Critical Internal Failure (reworded)", "629", "12", "Red", manual="ISM CM876 (FIS3)"),
        _fis("111", "Internal PIM Error", manual="PIM612 (FIS4)"),
    ]
    rows, stats = insite.build_dtcs(fis)
    fc = {r["display_code"]: r for r in rows}["Cummins FC 111"]
    assert "2 different meanings" in fc["description"]  # reworded title with the same SPN/FMI is one meaning
    assert "Internal PIM Error" in fc["description"]
    assert fc["spn"] is None and fc["severity"] is None
    assert stats["multi_meaning_codes"] == 1


def test_navigation_pages_and_mismatched_pages_are_dropped():
    fis = [
        _fis("111", "Welcome", sections={}, reason=None),  # FIS navigation page
        _fis("1695", "Sensor Supply 5 - Voltage Below Normal", "3513", "4", page="144-fc1696.htm"),
        _fis("1911", "Injector Metering Rail 1 Pressure", "157", "0", page="152-fc1911b.htm"),
    ]
    rows, stats = insite.build_dtcs(fis)
    codes = {r["display_code"] for r in rows}
    assert "Cummins FC 111" not in codes
    assert "Cummins FC 1695" not in codes and stats["fis_rows_dropped_page_mismatch"] == 1
    assert "Cummins FC 1911" in codes  # suffixed page of the same number is kept


def test_did_scaling_only_when_the_range_confirms_it():
    ok = {"datatype": "Fixed point", "data_length": 2, "sign": "U", "resolution": 0.125, "engr_min": 0.0,
          "engr_max": 8191.875}
    assert insite._did_scaling(ok)[:2] == (0.125, 0.0)
    shifted = dict(ok, engr_min=-40.0, engr_max=8151.875)
    assert insite._did_scaling(shifted)[:2] == (0.125, -40.0)
    wrong = {"datatype": "Fixed point", "data_length": 4, "sign": "S", "resolution": 0.015625, "engr_min": -512.0,
             "engr_max": 511.984375}
    assert insite._did_scaling(wrong)[:2] == (None, None)
    assert insite._did_scaling({"datatype": "Floating Point", "data_length": 4})[:2] == (None, None)


def test_merge_keeps_write_side_dids_out_and_builds_a_valid_package(tmp_path: Path):
    src = tmp_path / "cummins"
    write_json(src / "manifest.json", {
        "format_version": 1, "id": "cummins", "name": "Cummins Engines", "version": "0.4.0",
        "engine_api_min": "1.0.0", "engine_api_max": "1.9.0", "tier": 0,
        "match": {"makes": ["Cummins"], "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": [], "ecu_ids": []},
        "priority": 10, "capabilities": [], "files": [], "source": "synthetic", "coverage_note": "synthetic",
    })
    for name in ("dtcs.json", "pids.json", "ecus.json", "services.json", "vehicles.json"):
        write_json(src / name, [])
    ext = tmp_path / "insite"
    write_json(ext / "dataset.json", {
        "dids": [
            {"did": 256, "name": "Main Bearing Temperature", "kind": "measurement", "datatype": "Fixed point",
             "data_length": 2, "sign": "U", "resolution": 0.125, "engr_min": 0.0, "engr_max": 8191.875,
             "modules": [39]},
            {"did": 57000, "name": "Idle Shutdown Enable", "kind": "coding", "datatype": "Integer",
             "data_length": 1, "writable": True},
        ],
        "live": [{"token": 7, "name": "Engine Speed", "unit": "rpm", "scale": 0.125, "offset": 0.0}],
        "modules": [{"id": 39, "file": "apex80.cic", "name": "Signature/ISX", "tokens": 10}],
        "vehicles": [{"model": "ISX15 CM2350", "engine": "ISX15 CM2350", "module_ids": [39]}],
    })
    write_json(ext / "cache" / "fis_faults.json", [_fis("111", "ECM Critical Internal Failure", "629", "12", "Red")])
    result = insite.merge(ext, src, tmp_path / "out")
    assert result["valid"] and result["new_version"] == "0.5.0"
    out = tmp_path / "out"
    pids = {p["id"]: p for p in json.loads((out / "pids.json").read_text(encoding="utf-8"))}
    assert "did_0100" in pids and pids["did_0100"]["identifier"] == 256 and pids["did_0100"]["ecu_id"] == "insite_module_39"
    assert "did_dea8" not in pids  # coding DID left out
    assert "insite_tok_7" in pids
    vehicles = json.loads((out / "vehicles.json").read_text(encoding="utf-8"))
    assert vehicles[0]["ecu_ids"] == ["insite_module_39"]
    manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    assert "read_dtc" in manifest["capabilities"] and "write_data" not in manifest["capabilities"]
