"""DBC / KCD / Torque CSV readers. All values are fake placeholders."""

from __future__ import annotations

import pytest

from oem_packager import canid

DBC = '''VERSION ""
BU_: FAKE_ECU OTHER
BO_ 291 FAKE_STATUS: 8 FAKE_ECU
 SG_ FakeSpeed : 0|16@1+ (0.01,0) [0|655.35] "km/h" OTHER
 SG_ FakeTemp : 23|8@0- (1,-40) [0|0] "degC" OTHER
 SG_ FakeMux M : 32|2@1+ (1,0) [0|3] "" OTHER
 SG_ FakeA m1 : 40|8@1+ (1,0) [0|255] "" OTHER

BO_ 2566844926 FAKE_EXT: 8 Vector__XXX
 SG_ FakeFlag : 0|1@1+ (1,0) [0|1] "" OTHER

BO_ 3221225472 VECTOR__INDEPENDENT_SIG_MSG: 0 Vector__XXX
 SG_ Orphan : 0|8@1+ (1,0) [0|0] "" OTHER

CM_ BO_ 291 "Fake status message";
CM_ SG_ 291 FakeSpeed "Fake wheel
speed";
BA_ "GenMsgCycleTime" BO_ 291 100;
VAL_ 291 FakeMux 0 "Fake zero" 1 "Fake one" ;
'''


def test_parse_dbc():
    msgs = {m["name"]: m for m in canid.parse_dbc(DBC)}
    assert set(msgs) == {"FAKE_STATUS", "FAKE_EXT"}
    st = msgs["FAKE_STATUS"]
    assert (st["can_id"], st["is_extended"], st["length_bytes"], st["cycle_time_ms"]) == (0x123, False, 8, 100)
    assert st["transmitter"] == "FAKE_ECU" and st["description"] == "Fake status message"
    sig = {s["name"]: s for s in st["signals"]}
    assert sig["FakeSpeed"]["scale"] == 0.01 and sig["FakeSpeed"]["unit"] == "km/h"
    assert sig["FakeSpeed"]["description"] == "Fake wheel speed"
    t = sig["FakeTemp"]
    assert (t["byte_order"], t["is_signed"], t["offset"], t["minimum"]) == ("big_endian", True, -40, None)
    assert sig["FakeMux"]["is_multiplexer"] and [e["name"] for e in sig["FakeMux"]["enum_values"]] == ["Fake zero", "Fake one"]
    assert sig["FakeA"]["multiplex_value"] == 1
    ext = msgs["FAKE_EXT"]
    assert ext["is_extended"] and ext["can_id"] == 2566844926 & 0x1FFFFFFF and ext["transmitter"] is None


KCD = '''<NetworkDefinition xmlns="http://kayak.2codeornot2code.org/1.0">
 <Node id="1" name="Fake PCM"/>
 <Bus name="HS-CAN" baudrate="500000">
  <Message id="0x201" name="speed" length="8" interval="20">
   <Producer><NodeRef id="1"/></Producer>
   <Signal name="RPM" offset="15" length="16" endianess="big"><Value slope="0.25" intercept="0" unit="rev/min"/></Signal>
   <Signal name="Flag" offset="56" length="1"><LabelSet><Label value="1" name="Fake on"/></LabelSet></Signal>
  </Message>
 </Bus>
</NetworkDefinition>'''


def test_parse_kcd_big_endian_offset():
    (msg,) = canid.parse_kcd(KCD)
    assert (msg["can_id"], msg["cycle_time_ms"], msg["transmitter"], msg["bitrate"]) == (0x201, 20, "Fake PCM", 500000)
    rpm, flag = msg["signals"]
    # bytes 0-1 big endian: DBC start bit 7 (MSB of byte 0)
    assert (rpm["start_bit"], rpm["bit_length"], rpm["byte_order"], rpm["scale"]) == (7, 16, "big_endian", 0.25)
    assert flag["start_bit"] == 56 and flag["enum_values"] == [{"value": 1, "name": "Fake on"}]


@pytest.mark.parametrize("eq,expect", [
    ("A", {"linear": True, "byte_offset": 0, "bit_length": 8, "scale": 1, "offset": 0}),
    ("(A*256+B)/100", {"linear": True, "byte_offset": 0, "bit_length": 16, "scale": 0.01, "offset": 0}),
    ("((C*256+D)/16)-511.7", {"linear": True, "byte_offset": 2, "bit_length": 16, "scale": 0.0625, "offset": -511.7}),
    ("signed(A)", {"linear": True, "is_signed": True, "scale": 1, "offset": 0}),
    ("A*B", {"linear": False}),
    ("A+C", {"linear": False}),
    ("{A:7}", {"linear": False}),
    ("__import__('os')", {"linear": False}),
])
def test_analyse_equation(eq, expect):
    got = canid.analyse_equation(eq)
    for k, v in expect.items():
        assert got[k] == pytest.approx(v) if isinstance(v, float) else got[k] == v, (eq, got)


def test_letters_and_mode_pid():
    assert canid.letter_index("A") == 0 and canid.letter_index("Z") == 25 and canid.letter_index("AA") == 26
    assert canid.parse_mode_pid("0x22F40D") == (0x22, 0xF40D)
    assert canid.parse_mode_pid("2101") == (0x21, 0x01)
    assert canid.parse_mode_pid("x") == (None, None)
    assert canid.obd_response_id(0x7E4) == 0x7EC and canid.obd_response_id(0x7C6) is None


def test_parse_torque_csv():
    text = ('"Name","ShortName","ModeAndPID","Equation","Min Value","Max Value","Units","Header"\n'
            '"Fake temp","FT","0x22F40D","A-40","-40","215","C","7E0"\n'
            '"Fake odd","FO","2101","A*B","0","1","","7C6"\n')
    a, b = canid.parse_torque_csv(text)
    assert (a["service"], a["identifier"], a["header"], a["unit"]) == (0x22, 0xF40D, 0x7E0, "C")
    assert a["analysis"]["linear"] and a["analysis"]["offset"] == -40
    assert not b["analysis"]["linear"] and b["header"] == 0x7C6


def test_dbc_ns_keywords_do_not_swallow_the_file():
    text = 'NS_ :\n\tCM_\n\tVAL_\n\tBA_\n\nBU_: X\nBO_ 100 FAKE: 8 X\n SG_ A : 0|8@1+ (1,0) [0|0] "" X\n' \
           'CM_ SG_ 100 A "Fake \\"quoted\\"\nline";\n'
    (msg,) = canid.parse_dbc(text)
    assert msg["can_id"] == 100 and msg["signals"][0]["description"] == 'Fake "quoted" line'
