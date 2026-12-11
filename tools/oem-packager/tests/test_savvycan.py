"""import-savvycan, import-dbc and gaps. Captures and trees are synthetic; values come from SAE J1979 examples
(RPM = (256A+B)/4) or are fake placeholders, never real vehicle specs."""

from __future__ import annotations

import json
import shutil
from pathlib import Path

import pytest

from oem_packager import cli, savvycan
from oem_packager.package import PackageError, check_source

from .helpers import ecu, valid_tree, write_json

TEMPLATE = Path(__file__).resolve().parent.parent / "templates" / "savvycan"
HEADER = "Time Stamp,ID,Extended,Dir,Bus,LEN,D1,D2,D3,D4,D5,D6,D7,D8\n"


def _csv(path: Path, header: str, *rows: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(header.rstrip("\n") + "\n" + "".join(r + "\n" for r in rows), encoding="utf-8")


def _staging(root: Path, *, capture: str | None = None, items=(), obs=(), ecus=(), onboard=(), dtcs=(),
             session_file="captures/S01.csv") -> Path:
    st = root / "staging"
    _csv(st / "sessions.csv", "session_id,capture_file,date,vehicle_ref,scan_tool,scan_tool_version,vci,bitrate,"
         "id_format,key_state,engine_state,menu_path,notes", f"S01,{session_file},2026-12-10,V01,tool,1,vci,500000,11,"
         "on,running,Live data,")
    if capture is not None:
        (st / session_file).parent.mkdir(parents=True, exist_ok=True)
        (st / session_file).write_text(capture, encoding="utf-8")
    _csv(st / "ecus.csv", "ecu_id,name,request_id,response_id,is_extended,source_address,target_address,protocol,"
         "evidence", *ecus)
    _csv(st / "data_items.csv", "pid_id,ecu_id,service,identifier,name_on_tool,unit,byte_start,byte_length,signed,"
         "byte_order,scaling_kind,scale,offset,scaling_source,evidence", *items)
    _csv(st / "observations.csv", "session_id,time_s,pid_id,raw_hex,displayed_value,displayed_unit,screen_ref", *obs)
    _csv(st / "onboard_tests.csv", "file,record_id,ecu_id,did,routine_id,reset_type,data_hex,evidence,screen_ref",
         *onboard)
    _csv(st / "dtcs.csv", "display_code,numeric_code_hex,ecu_id,service,status_byte,description_on_tool,system,"
         "severity_on_tool,evidence,screen_ref", *dtcs)
    return st


RPM_CAPTURE = HEADER + (
    "12000000,000007E0,false,Rx,0,8,02,01,0C,00,00,00,00,00\n"
    "12012000,000007E8,false,Rx,0,8,04,41,0C,0B,B8,00,00,00\n"
    "30000000,000007E0,false,Rx,0,8,02,01,0C,00,00,00,00,00\n"
    "30012000,000007E8,false,Rx,0,8,04,41,0C,1F,40,00,00,00\n")
ECM_ROW = "TCM,Transmission control module,0x7E0,0x7E8,false,,,uds,S01@12.000-12.012"
RPM_ITEM = "rpm,TCM,0x01,0x0C,Engine RPM,rpm,0,2,false,big,linear,,,observations,S01@12.0; S01@30.0"


def test_fits_scale_from_capture_frames(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    st = _staging(tmp_path, capture=RPM_CAPTURE, ecus=[ECM_ROW], items=[RPM_ITEM],
                  obs=["S01,12.05,rpm,,750,rpm,", "S01,30.05,rpm,,2000,rpm,"])
    report = savvycan.import_savvycan(st, into=tree)
    assert report["errors"] == [], report
    pid = next(p for p in json.loads((tree / "pids.json").read_text()) if p["id"] == "rpm")
    assert (pid["scale"], pid["offset"]) == (0.25, 0)
    assert pid["service"] == 1 and pid["identifier"] == 0x0C and pid["bit_length"] == 16
    tcm = json.loads((tree / "ecus.json").read_text())[0]
    assert (tcm["request_id"], tcm["response_id"]) == (0x7E0, 0x7E8)
    assert "uds" in tcm["protocols"] and "j1939" in tcm["protocols"]
    manifest = json.loads((tree / "manifest.json").read_text())
    assert "live_data" in manifest["capabilities"] and manifest["tier"] == 2
    assert "savvycan_imports" in json.loads((tree / "import_report.json").read_text())


def test_one_reading_is_not_enough(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    st = _staging(tmp_path, capture=RPM_CAPTURE, ecus=[ECM_ROW], items=[RPM_ITEM], obs=["S01,12.05,rpm,,750,rpm,"])
    report = savvycan.import_savvycan(st, into=tree)
    pid = next(p for p in json.loads((tree / "pids.json").read_text()) if p["id"] == "rpm")
    assert pid["scale"] is None and pid["offset"] is None
    assert any("two or more" in w for w in report["warnings"])


def test_citation_that_does_not_match_readings_is_rejected(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    item = "rpm,TCM,0x01,0x0C,Engine RPM,rpm,0,2,false,big,linear,0.5,0,FAKE STANDARD,S01@12.0"
    st = _staging(tmp_path, ecus=[ECM_ROW], items=[item], obs=["S01,12.0,rpm,0BB8,750,rpm,"])
    report = savvycan.import_savvycan(st, into=tree)
    assert any("does not match" in r for r in report["rejected"])
    assert all(p["id"] != "rpm" for p in json.loads((tree / "pids.json").read_text()))


def test_row_without_evidence_is_rejected(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    st = _staging(tmp_path, ecus=["TCM,Transmission control module,0x7E1,0x7E9,false,,,uds,"])
    report = savvycan.import_savvycan(st, into=tree)
    assert any("no evidence" in r for r in report["rejected"])
    assert json.loads((tree / "ecus.json").read_text())[0]["request_id"] is None


def test_existing_values_are_kept_and_reported(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    write_json(tree / "ecus.json", [ecu(request_id=0x7E1, response_id=0x7E9, is_extended=False)])
    st = _staging(tmp_path, ecus=[ECM_ROW])
    report = savvycan.import_savvycan(st, into=tree)
    assert json.loads((tree / "ecus.json").read_text())[0]["request_id"] == 0x7E1
    assert any("request_id" in c for c in report["conflicts"])
    savvycan.import_savvycan(st, into=tree, overwrite=True)
    assert json.loads((tree / "ecus.json").read_text())[0]["request_id"] == 0x7E0


def test_rerun_is_idempotent(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    st = _staging(tmp_path, capture=RPM_CAPTURE, ecus=[ECM_ROW], items=[RPM_ITEM],
                  obs=["S01,12.05,rpm,,750,rpm,", "S01,30.05,rpm,,2000,rpm,"],
                  dtcs=["P0300,0300,TCM,0x03,,Fake description,Engine,,S01@40.0,"])
    savvycan.import_savvycan(st, into=tree)
    before = {p.name: p.read_bytes() for p in tree.iterdir() if p.is_file() and p.name != "import_report.json"}
    report = savvycan.import_savvycan(st, into=tree)
    after = {p.name: p.read_bytes() for p in tree.iterdir() if p.is_file() and p.name != "import_report.json"}
    assert before == after
    assert report["conflicts"] == []


def test_onboard_test_identifiers_fill_documentation_only_records(tmp_path):
    tree = valid_tree(tmp_path / "tree", format_version=2, capabilities=["read_dtc", "actuator_test",
                                                                         "reset_services"])
    gate = {"required_capability": "actuator_test", "safety_warning_refs": ["sw-fake"], "confidence": "source",
            "source": "fake"}
    write_json(tree / "actuators.json", [dict(gate, id="a1", ecu_id="TCM", name="Fake test", method="io_control",
                                              did=None, routine_id=None)])
    write_json(tree / "resets.json", [dict(gate, id="r1", ecu_id="TCM", name="Fake reset", method="routine",
                                           routine_id=None, purpose="other", required_capability="reset_services")])
    st = _staging(tmp_path, onboard=["actuators,a1,,0xF1A0,0x0203,,,S01@5.0-5.1,", "resets,r1,,,0x0204,,,S01@9.0,",
                                     "resets,missing,,,0x1,,,S01@9.0,"])
    report = savvycan.import_savvycan(st, into=tree)
    assert report["errors"] == [], report
    a1 = json.loads((tree / "actuators.json").read_text())[0]
    assert a1["did"] == 0xF1A0 and a1["routine_id"] is None and a1["confidence"] == "observed"
    assert json.loads((tree / "resets.json").read_text())[0]["routine_id"] == 0x0204
    assert any("no record 'missing'" in r for r in report["rejected"])
    _, _, errors, warnings = check_source(tree)
    assert errors == [] and not any("documentation only" in w for w in warnings)


def test_simulated_capture_is_refused(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    capture = ("date x\nbase hex  timestamps absolute\n// simulated\nBegin Triggerblock x\n"
               "   0.012000 1  7E8             Rx   d 8 04 41 0C 0B B8 00 00 00\nEnd TriggerBlock\n")
    st = _staging(tmp_path, capture=capture, session_file="captures/S01.asc")
    with pytest.raises(PackageError, match="simulator"):
        savvycan.import_savvycan(st, into=tree)


def test_asc_and_multiframe_responses(tmp_path):
    asc = tmp_path / "x.asc"
    asc.write_text("Begin Triggerblock x\n"
                   "   1.000000 1  7E8             Rx   d 8 10 0A 62 F1 90 41 42 43\n"
                   "   1.010000 1  7E8             Rx   d 8 21 44 45 46 47 48 00 00\n"
                   "   2.000000 1  18DAF110x       Rx   d 8 03 41 0C 00 00 00 00 00\n", encoding="utf-8")
    cap = savvycan.read_capture(asc)
    assert cap["format"] == "asc" and cap["frames"][2].ext
    (t, payload), = savvycan.isotp_messages(cap["frames"], 0x7E8)
    assert t == 1.01 and payload == bytes.fromhex("62F190414243444546 47".replace(" ", ""))
    assert savvycan.value_bytes(payload, 0x22, 0xF190, 0, 3) == b"ABC"


def test_new_tree_from_example_builds(tmp_path):
    out = tmp_path / "new"
    report = savvycan.import_savvycan(TEMPLATE / "_example", out=out)
    assert report["errors"] == [], report
    assert cli.main(["build", "--src", str(out), "--out", str(tmp_path / "x.gseoem")]) == 0


def test_import_dbc(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    dbc = tmp_path / "fake.dbc"
    dbc.write_text('BO_ 291 FAKE_STATUS: 8 TCMNODE\n'
                   ' SG_ FakeSpeed : 0|16@1+ (0.01,0) [0|655.35] "km/h" Vector__XXX\n'
                   'BA_ "GenMsgCycleTime" BO_ 291 100;\n', encoding="utf-8")
    report = savvycan.import_dbc([dbc], tree, transmitters={"TCMNODE": "TCM"})
    assert report["errors"] == [], report
    msgs = json.loads((tree / "signals.json").read_text())
    assert msgs[0]["can_id"] == 0x123 and msgs[0]["transmitter_ecu_id"] == "TCM"
    assert msgs[0]["confidence"] == "observed" and msgs[0]["cycle_time_ms"] == 100
    assert json.loads((tree / "manifest.json").read_text())["format_version"] == 2
    again = savvycan.import_dbc([dbc], tree)
    assert again["conflicts"] and len(json.loads((tree / "signals.json").read_text())) == 1


def test_gaps_and_prefilled_staging(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    report = savvycan.gaps(tree)
    assert [e["id"] for e in report["ecus_unaddressed"]] == ["TCM"]
    assert report["pids_no_unit"]
    st = tmp_path / "work"
    savvycan.write_gap_staging(report, TEMPLATE, st)
    assert not (st / "_example").exists()
    assert "TCM,Transmission control module" in (st / "ecus.csv").read_text()
    # The pre-filled rows have no evidence yet, so importing them changes nothing.
    shutil.copy(st / "ecus.csv", st / "ecus.csv.bak")
    result = savvycan.import_savvycan(st, into=tree)
    assert result["summary"]["ecus.json"] == {"added": 0, "updated": 0}


def test_fit_prefers_simple_numbers():
    pts = [(0, -40.0, 0.5), (100, 60.0, 0.5), (215, 175.0, 0.5)]
    assert savvycan.fit_linear(pts) == (1.0, -40.0)
    assert savvycan.fit_linear([(5, 1.0, 0.05)]) is None
