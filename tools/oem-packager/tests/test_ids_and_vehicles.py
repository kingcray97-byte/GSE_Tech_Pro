"""Id rules that mirror the C# loader, the engine-range check, and the component vehicle entries."""

from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

from oem_packager import model, nexiq, source
from oem_packager.package import build_package, name_problem, validate_path
from oem_packager.validate import id_problem, validate_content, validate_manifest

from .helpers import dtc, ecu, manifest, pid, service, valid_tree


@pytest.mark.parametrize("raw", ["pid_ffff_requested_torque_!", "x y", "a?b", "ünïcode", "-leading"])
def test_safe_id_output_always_passes_the_loader_rule(raw):
    out = nexiq.safe_id(raw)
    assert re.match(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", out)
    assert id_problem(out) is None


def test_safe_id_keeps_already_valid_tokens_and_separates_colliding_ones():
    assert nexiq.safe_id("DP_1941_Trans_Input_Shaft_Speed") == "dp_1941_trans_input_shaft_speed"
    assert nexiq.safe_id("PID_FFFF_X_!") != nexiq.safe_id("PID_FFFF_X_?")  # digest keeps them distinct
    assert nexiq.safe_id("PID_FFFF_X_!") == nexiq.safe_id("PID_FFFF_X_!")  # and deterministic


def test_safe_id_is_at_most_64_characters():
    assert len(nexiq.safe_id("PID_" + "x!" * 80)) <= 64


def test_pid_record_uses_the_sanitized_id_and_keeps_the_raw_token_in_source():
    rec = nexiq.pid_record(nexiq.PidFinding("PID_FFFF_REQUESTED_TORQUE_!", "FFFF", "REQUESTED TORQUE !", (), None, None),
                           "Allison_Gen_4_1K2K.BIN")
    assert id_problem(rec["id"]) is None
    assert "token PID_FFFF_REQUESTED_TORQUE_!" in rec["source"]
    assert rec["name"] == "REQUESTED TORQUE !"


@pytest.mark.parametrize("bad", ["pid!", "pid?", "a b", "trailing.", "CON", "con.txt", "-x", ""])
def test_non_manifest_ids_are_rejected(bad):
    assert id_problem(bad) is not None


@pytest.mark.parametrize("bad", ["Allison", "bad_id!", "-x", "trailing.", "a" * 65])
def test_manifest_id_is_lowercase_and_length_limited(bad):
    assert id_problem(bad, manifest=True) is not None


def test_manifest_id_rule_allows_dot_underscore_hyphen():
    assert id_problem("allison.gen4_1k2k-x", manifest=True) is None


def test_content_validator_rejects_bad_pid_and_ecu_ids():
    errors = validate_content(manifest(), {
        "pids.json": [pid("pid_ffff_requested_torque_!")],
        "ecus.json": [ecu(id="bad id")],
    })[0]
    assert any("PID id 'pid_ffff_requested_torque_!'" in e for e in errors)
    assert any("ECU id 'bad id'" in e for e in errors)


def test_reserved_device_names_are_refused_in_package_paths():
    assert name_problem("strings/CON.json") is not None
    assert name_problem("procedures/NUL.json") is not None


def test_dtc_duplicates_are_case_insensitive_like_the_loader():
    errors = validate_content(manifest(), {"dtcs.json": [dtc("p0122"), dtc("P0122")]})[0]
    assert any("duplicate DTC display code 'P0122'" in e for e in errors)


def test_dtc_code_rules_match_the_loader():
    assert validate_content(manifest(), {"dtcs.json": [dtc("")]})[0]
    assert validate_content(manifest(), {"dtcs.json": [dtc(" P0122")]})[0]
    assert validate_content(manifest(), {"dtcs.json": [dtc("P\t0122")]})[0]


def test_engine_api_range_must_contain_the_engine_version():
    errors, _ = validate_manifest(manifest(engine_api_min="2.0.0", engine_api_max="2.9.0"))
    assert any("this engine is 1.1.0" in e for e in errors)
    errors, _ = validate_manifest(manifest(engine_api_min="1.0.0", engine_api_max="1.1.0"))
    assert not any("this engine" in e for e in errors)


def test_capability_names_follow_the_loader_pattern():
    errors, _ = validate_manifest(manifest(capabilities=["Read_DTC"]))
    assert any("must be lowercase" in e for e in errors)


def test_service_parameter_types_follow_the_loader():
    svc = service(parameters=[{"name": "p", "type": "float", "default": None, "choices": [], "description": None}])
    errors = validate_content(manifest(), {"services.json": [svc]})[0]
    assert any("unknown type 'float'" in e for e in errors)
    svc = service(parameters=[{"name": "p", "type": "enum", "default": None, "choices": [], "description": None}])
    errors = validate_content(manifest(), {"services.json": [svc]})[0]
    assert any("no choices" in e for e in errors)


def test_bitfield_bit_index_range_is_0_to_63():
    bad = pid("b1", scaling_kind="bitfield", bits=[{"bit": 64, "name": "x"}])
    errors = validate_content(manifest(), {"pids.json": [bad]})[0]
    assert any("bit index 64" in e for e in errors)


def test_component_vehicle_entry_is_marked_as_component_level():
    veh = source.component_vehicle("Allison", "Gen 3", "heavy_duty", ["TCM"], "Allison_Gen_3.BIN")
    assert veh["make"] == "Allison" and veh["region"] == "heavy_duty"
    assert veh["year"] is None and veh["engine"] is None and veh["ecu_ids"] == ["TCM"]
    assert "component-level" in veh["source"] and "not an OEM vehicle application" in veh["source"]


def test_vehicle_ecu_reference_must_exist():
    veh = {"year": None, "make": "Allison", "model": "Gen 3", "region": "heavy_duty", "engine": None,
           "ecu_ids": ["TCM"], "source": None}
    errors = validate_content(manifest(), {"ecus.json": [], "vehicles.json": [veh]})[0]
    assert any("unknown ECU id 'TCM'" in e for e in errors)


def test_imported_family_writes_one_component_vehicle(tmp_path: Path):
    from tests.test_source_import import _parsers
    source.import_nexiq(
        bin_path=Path("g.BIN"), en_path=None, out_dir=tmp_path / "g", package_id="allison.gen3", name="Allison Gen 3",
        version="0.1.0", make="Allison", region="heavy_duty", priority=10, parsers=_parsers(["P0122"], []),
        model_name="Gen 3",
    )
    vehicles = json.loads((tmp_path / "g" / "vehicles.json").read_text(encoding="utf-8"))
    assert [(v["make"], v["model"]) for v in vehicles] == [("Allison", "Gen 3")]
    assert validate_path(tmp_path / "g").ok


def test_built_package_with_vehicles_validates(tmp_path: Path):
    tree = valid_tree(tmp_path / "src")
    (tree / "vehicles.json").write_text(json.dumps([
        {"year": None, "make": "Allison", "model": "Gen 3", "region": "heavy_duty", "engine": None,
         "ecu_ids": ["TCM"], "source": "synthetic"}]), encoding="utf-8")
    build_package(tree, tmp_path / "v.gseoem")
    report = validate_path(tmp_path / "v.gseoem")
    assert report.ok, report.errors
    assert report.counts["vehicles"] == 1