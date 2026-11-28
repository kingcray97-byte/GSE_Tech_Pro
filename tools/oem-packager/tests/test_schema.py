"""ADR-015 schema rules and the safety gate for state-changing services (negative and positive cases)."""

from __future__ import annotations

from oem_packager.validate import validate_content, validate_manifest

from .helpers import dtc, ecu, manifest, pid, service


def _errors(man, content):
    return validate_content(man, content)[0]


def test_manifest_required_rules():
    errors, _ = validate_manifest(manifest(tier=4))
    assert any("tier" in e for e in errors)
    errors, _ = validate_manifest(manifest(version="0.1"))
    assert any("version" in e for e in errors)
    errors, _ = validate_manifest(manifest(id="Bad Id"))
    assert any("id" in e for e in errors)
    errors, _ = validate_manifest(manifest(engine_api_min="2.0.0", engine_api_max="1.0.0"))
    assert any("engine_api_min" in e for e in errors)
    errors, _ = validate_manifest(manifest(capabilities=["launch_missiles"]))
    assert any("unknown capability" in e for e in errors)
    errors, _ = validate_manifest(manifest(format_version=2))
    assert any("format_version" in e for e in errors)


def test_manifest_match_rejects_unknown_region_and_protocol():
    man = manifest()
    man["match"]["regions"] = ["mars"]
    man["match"]["protocols"] = ["j1587"]  # not a ProtocolType member, so the loader cannot express it
    errors, _ = validate_manifest(man)
    assert any("unknown region 'mars'" in e for e in errors)
    assert any("unknown protocol 'j1587'" in e for e in errors)


def test_duplicate_display_codes_are_rejected():
    errors = _errors(manifest(), {"dtcs.json": [dtc("P0122"), dtc("P0122")]})
    assert any("duplicate DTC display code 'P0122'" in e for e in errors)


def test_numeric_code_is_not_a_key_so_shared_numeric_codes_are_fine():
    records = [dtc("P0122", numeric_code="1234"), dtc("P0123", numeric_code="1234")]
    assert _errors(manifest(), {"dtcs.json": records}) == []


def test_unknown_ecu_reference_is_rejected():
    man = manifest(match={"makes": ["Allison"], "year_min": None, "year_max": None, "regions": [],
                          "protocols": [], "ecu_ids": ["GHOST"]})
    errors = _errors(man, {"ecus.json": [ecu()]})
    assert any("references unknown ECU 'GHOST'" in e for e in errors)
    errors = _errors(manifest(), {"ecus.json": [ecu()], "vehicles.json": [
        {"year": None, "make": "Allison", "model": "X", "region": "heavy_duty", "engine": None,
         "ecu_ids": ["NOPE"], "source": None}]})
    assert any("references unknown ECU id 'NOPE'" in e for e in errors)


def test_uds_address_fields_must_be_in_range():
    errors = _errors(manifest(), {"ecus.json": [ecu(request_id=0x2000000000)]})
    assert any("CAN ids" in e for e in errors)
    errors = _errors(manifest(), {"ecus.json": [ecu(target_address=300)]})
    assert any("J1939 addresses" in e for e in errors)


def test_state_changing_service_without_capability_is_refused():
    svc = service(id="clear", service_id="uds.0x14", is_state_changing=True, required_capability="clear_dtc",
                  safety_warning_refs=["stored-pressure"])
    errors = _errors(manifest(capabilities=["read_dtc"]), {"services.json": [svc]})
    assert any("which the manifest does not declare" in e for e in errors)


def test_state_changing_service_without_warning_reference_is_refused():
    svc = service(id="clear", service_id="uds.0x14", is_state_changing=True, required_capability="clear_dtc",
                  safety_warning_refs=[])
    errors = _errors(manifest(capabilities=["read_dtc", "clear_dtc"]), {"services.json": [svc]})
    assert any("must carry at least one safety_warning_refs entry" in e for e in errors)


def test_state_changing_sid_cannot_be_downgraded_to_read_only():
    svc = service(id="clear", service_id="uds.0x14", is_state_changing=False)
    errors = _errors(manifest(), {"services.json": [svc]})
    assert any("not marked is_state_changing" in e for e in errors)


def test_unknown_uds_sid_is_not_in_the_whitelist():
    svc = service(id="odd", service_id="uds.0x34", is_state_changing=False)
    errors = _errors(manifest(), {"services.json": [svc]})
    assert any("not in the engine whitelist" in e for e in errors)


def test_state_changing_service_with_capability_and_warning_is_accepted():
    svc = service(id="clear", service_id="uds.0x14", is_state_changing=True, required_capability="clear_dtc",
                  safety_warning_refs=["stored-pressure"])
    assert _errors(manifest(capabilities=["read_dtc", "clear_dtc"]), {"services.json": [svc]}) == []


def test_read_only_templates_need_no_gate():
    svc = service(id="read_dtc", service_id="uds.0x19", is_state_changing=False)
    assert _errors(manifest(), {"services.json": [svc]}) == []


def test_tier_claims_must_match_content():
    errors = _errors(manifest(tier=1), {"pids.json": [pid("p1")]})
    assert any("tier >= 1 claims PID names/units" in e for e in errors)
    errors = _errors(manifest(tier=2), {"pids.json": [pid("p1", unit="kPa")], "ecus.json": [ecu()]})
    assert any("tier >= 2 claims addressing" in e for e in errors)
    errors = _errors(manifest(tier=3), {})
    assert any("tier 3 claims procedures" in e for e in errors)
    assert _errors(manifest(tier=1), {"pids.json": [pid("p1", unit="kPa")]}) == []


def test_tier_zero_with_units_is_only_a_warning():
    _, warnings = validate_content(manifest(tier=0), {"pids.json": [pid("p1", unit="kPa")]})
    assert any("tier 0 but 1 PID(s) have units" in w for w in warnings)


def test_pid_scaling_kind_rules():
    errors = _errors(manifest(), {"pids.json": [pid("e1", scaling_kind="enumeration")]})
    assert any("enumeration needs enum_values" in e for e in errors)
    errors = _errors(manifest(), {"pids.json": [pid("b1", scaling_kind="bitfield")]})
    assert any("bitfield needs bits" in e for e in errors)
    errors = _errors(manifest(), {"pids.json": [pid("x1", scaling_kind="voodoo")]})
    assert any("unknown scaling kind" in e for e in errors)


def test_procedure_id_must_match_file_name():
    errors = _errors(manifest(), {"procedures/fluid.json": {"id": "other", "name": "x", "steps": []}})
    assert any("must match the file name" in e for e in errors)