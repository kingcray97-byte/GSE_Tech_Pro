"""DTC and PID mapping from parser string pools, using synthetic pools only (no Reference/ needed)."""

from __future__ import annotations

from oem_packager import nexiq


def _by_code(findings):
    return {f.display_code: f for f in findings}


def test_gen3_layout_description_precedes_code_single_occurrence():
    text = [
        "Pedal Position Sensor Circuit Low Voltage",
        "Pedal Position Sensor Circuit Low Voltage",
        "P0122",
        "Status",
        "DTC Group",
        "Pedal Position Sensor Circuit High Voltage",
        "P0123",
    ]
    found = _by_code(nexiq.extract_dtc_findings(text, text))
    assert found["P0122"].description == "Pedal Position Sensor Circuit Low Voltage"
    assert found["P0122"].confidence == nexiq.CONF_SINGLE
    assert found["P0123"].description == "Pedal Position Sensor Circuit High Voltage"


def test_gen4_layout_code_repeated_around_description_is_corroborated():
    text = ["C1312", "Retarder Request Sensor Failed Low", "C1312", "C_5312"]
    found = _by_code(nexiq.extract_dtc_findings(text, ()))
    assert found["C1312"].description == "Retarder Request Sensor Failed Low"
    assert found["C1312"].confidence == nexiq.CONF_CORROBORATED
    assert found["C1312"].occurrences == 2


def test_truncated_label_is_rejected_when_a_longer_form_exists():
    text = ["Vehicle Speed Sensor Circuit", "Vehicle Speed Sensor Circuit Intermittent", "P0500"]
    found = _by_code(nexiq.extract_dtc_findings(text, text))
    # "Vehicle Speed Sensor Circuit" is a strict prefix of another string in the pool, so it is never used.
    assert found["P0500"].description != "Vehicle Speed Sensor Circuit"
    assert found["P0500"].description == "Vehicle Speed Sensor Circuit Intermittent"


def test_truncated_label_with_no_other_candidate_leaves_description_null():
    # The short label is a prefix of a longer string elsewhere in the pool, and no other candidate is nearby.
    pool = ["Vehicle Speed Sensor Circuit", "P0500", "Status", "DTC Group", "Frame Number",
            "Vehicle Speed Sensor Circuit Intermittent"]
    found = _by_code(nexiq.extract_dtc_findings(pool, pool))
    assert found["P0500"].description is None
    assert found["P0500"].confidence == nexiq.CONF_NONE


def test_text_after_a_code_that_belongs_to_the_next_code_is_not_used():
    # The P0560 failure mode: text after P0560 is the description of P0650, which follows it.
    text = ["P0560", "Malfunction Indicator Lamp (MIL) Control Circuit", "P0650"]
    found = _by_code(nexiq.extract_dtc_findings(text, text))
    assert found["P0560"].description is None
    assert found["P0650"].description == "Malfunction Indicator Lamp (MIL) Control Circuit"


def test_ui_labels_and_lowercase_fragments_are_rejected():
    lowercase = ["ransmission Pressure Switch Solenoid", "P0872"]
    found = _by_code(nexiq.extract_dtc_findings(lowercase, lowercase))
    assert found["P0872"].description is None
    ui = ["Status", "DTC Group", "P0873"]
    found = _by_code(nexiq.extract_dtc_findings(ui, ui))
    assert found["P0873"].description is None


def test_conflicting_adjacent_texts_leave_description_null_and_list_alternates():
    text = ["Alpha beta gamma", "P0100", "Delta epsilon zeta", "P0100"]
    found = _by_code(nexiq.extract_dtc_findings(text, text))
    assert found["P0100"].description is None
    assert found["P0100"].confidence == nexiq.CONF_CONFLICTING
    assert set(found["P0100"].alternates) == {"Alpha beta gamma", "Delta epsilon zeta"}


def test_codes_are_unique_and_keep_pool_order_and_have_no_numeric_key():
    pool = ["U0100", "P0122", "U0100", "junk", "B1234"]
    findings = nexiq.extract_dtc_findings(pool, pool)
    assert [f.display_code for f in findings] == ["U0100", "P0122", "B1234"]


def test_dtc_record_has_exact_contract_keys_and_no_invented_fields():
    finding = nexiq.DtcFinding("P0122", "Pedal Position Sensor Circuit Low Voltage", nexiq.CONF_SINGLE, 1, True, "EN string #1")
    record = nexiq.dtc_record(finding, "Allison_Gen_3.BIN + Allison_Gen_3.EN")
    assert set(record) == {"display_code", "numeric_code", "description", "system", "severity", "spn", "fmi",
                           "protocol", "source"}
    assert record["numeric_code"] is None and record["spn"] is None and record["fmi"] is None
    assert "description confidence=single" in record["source"]


def test_pid_tokens_from_both_prefixes_with_range_hint_and_format():
    pool = [
        "DP_1941_Trans_Input_Shaft_Speed", "%.0f", "%.0f",
        "DP_19FD_Present_Gear_Ratio", "%.2f", "%.2f", "8191.875", "8191.875", "0", "0",
        "PID_1927_ENGINE_SPEED", "%u", "%u",
    ]
    found = {f.token: f for f in nexiq.extract_pid_findings(pool)}
    assert found["DP_1941_Trans_Input_Shaft_Speed"].range_max is None
    assert found["DP_19FD_Present_Gear_Ratio"].range_max == 8191.875
    assert found["DP_19FD_Present_Gear_Ratio"].range_min == 0.0
    assert found["PID_1927_ENGINE_SPEED"].name == "ENGINE SPEED"
    assert found["PID_1927_ENGINE_SPEED"].pid_hex == "1927"


def test_pid_record_leaves_units_scale_and_offset_null():
    finding = nexiq.PidFinding("DP_11A2_Num_Of_Current_Mal_Functions", "11A2", "Num Of Current Mal Functions",
                               ("%d",), 255.0, 0.0)
    record = nexiq.pid_record(finding, "Allison_Gen_3.BIN")
    assert record["id"] == "dp_11a2_num_of_current_mal_functions"
    assert record["unit"] is None and record["scale"] is None and record["offset"] is None
    assert record["scaling_kind"] == "linear"
    assert "range hint max=255 min=0" in record["source"]


def test_duplicate_pid_tokens_are_kept_once():
    pool = ["PID_1927_X_Y", "%u", "%u", "PID_1927_X_Y", "%u", "%u"]
    assert len(nexiq.extract_pid_findings(pool)) == 1