"""signals.json and the PID request fields (ADR-015 section 11). All values are fake placeholders."""

from __future__ import annotations

import pytest

from oem_packager.validate import validate_content

from .helpers import ecu, manifest, pid


def _msg(**overrides):
    rec = {"id": "m1", "name": "FAKE_STATUS", "can_id": 0x123, "length_bytes": 8, "transmitter_ecu_id": "TCM",
           "confidence": "observed",
           "signals": [{"name": "FakeSpeed", "start_bit": 0, "bit_length": 16, "byte_order": "little_endian",
                        "scale": 0.01, "offset": 0, "unit": "km/h"},
                       {"name": "FakeGear", "start_bit": 23, "bit_length": 4, "byte_order": "big_endian"}]}
    rec.update(overrides)
    return rec


def _errors(man, content):
    return validate_content(man, content)[0]


def test_signals_validate():
    assert _errors(manifest(format_version=2), {"ecus.json": [ecu()], "signals.json": [_msg()]}) == []


def test_signals_need_format_two():
    errors = _errors(manifest(), {"ecus.json": [ecu()], "signals.json": [_msg()]})
    assert any("needs format_version 2" in e for e in errors)


@pytest.mark.parametrize("overrides,fragment", [
    ({"can_id": 0x800}, "11-bit identifier"),
    ({"can_id": 0x800, "is_extended": True}, None),
    ({"transmitter_ecu_id": "NOPE"}, "unknown ECU id 'NOPE'"),
    ({"network_id": "nope"}, "network_id 'nope'"),
    ({"length_bytes": 2, "signals": [{"name": "w", "start_bit": 8, "bit_length": 16}]}, "outside the 2-byte payload"),
    ({"signals": [{"name": "x", "byte_order": "middle"}]}, "unknown byte_order 'middle'"),
    ({"signals": [{"name": "x"}, {"name": "x"}]}, "lists signal 'x' twice"),
    ({"signals": [{"name": "x", "scale": "big"}]}, "scale must be a finite number"),
    ({"confidence": "guess"}, "unknown confidence 'guess'"),
])
def test_signal_rules(overrides, fragment):
    errors = _errors(manifest(format_version=2), {"ecus.json": [ecu()], "signals.json": [_msg(**overrides)]})
    if fragment is None:
        assert errors == []
    else:
        assert any(fragment in e for e in errors), errors


def test_pid_request_fields():
    good = pid("fake-pid", ecu_id="TCM", service=0x22, identifier=0xF40D, byte_offset=0, bit_length=8, is_signed=False,
               byte_order="big_endian")
    assert _errors(manifest(), {"ecus.json": [ecu()], "pids.json": [good]}) == []
    bad = dict(good, ecu_id="NOPE", service=0x100, bit_length=0, byte_order="middle", is_signed="yes")
    errors = _errors(manifest(), {"ecus.json": [ecu()], "pids.json": [bad]})
    for fragment in ("unknown ECU id 'NOPE'", "service must be", "bit_length must be", "unknown byte_order",
                     "is_signed must be"):
        assert any(fragment in e for e in errors), (fragment, errors)
