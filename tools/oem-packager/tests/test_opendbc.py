"""import-opendbc: ECU addressing, topology and vehicle years read from an opendbc checkout as syntax trees.

The opendbc tree here is synthetic (fake brand, fake ids). It mimics opendbc's file layout only.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from oem_packager import cli, opendbc
from oem_packager.package import build_package, validate_path

VALUES = '''
from opendbc.car.fw_query_definitions import FwQueryConfig, Request, StdQueries
from opendbc.car.structs import CarParams
Ecu = CarParams.Ecu
FAKE_RX_OFFSET = 0x20
FAKE_OTHER_OFFSET = -0x10
BLOCKS = [(1, [Ecu.eps])]

class CAR(Platforms):
  FAKE_ONE = FakeConfig([FakeCarDocs("Toyota Fake One 2019-21"), FakeCarDocs("Lexus Fake One 2020")], specs)
  FAKE_TWO = FakeConfig([FakeCarDocsHW3("Škoda Fake Two 2018, 2020-21")], specs)
  FAKE_RAM = FakeConfig([FakeCarDocs("Ram 1500 2019-20")], specs)
  FAKE_DASHCAM = FakeConfig([], specs)

FW_QUERY_CONFIG = FwQueryConfig(
  requests=[
    Request([StdQueries.A], [StdQueries.B], whitelist_ecus=[Ecu.engine, Ecu.abs], bus=0),
    Request([StdQueries.A], [StdQueries.B], whitelist_ecus=[Ecu.abs], rx_offset=FAKE_RX_OFFSET),
    Request([StdQueries.A], [StdQueries.B], whitelist_ecus=[Ecu.eps], rx_offset=FAKE_OTHER_OFFSET),
    *[Request([StdQueries.A], [StdQueries.B], whitelist_ecus=ecus, bus=0) for _, ecus in BLOCKS],
  ],
  extra_ecus=[(Ecu.hvac, 0x7b0, None), (Ecu.engine, 0x7df, None)],
)
'''

FINGERPRINTS = '''
FW_VERSIONS: OfflineFwVersions = {
  CAR.FAKE_ONE: {
    (Ecu.engine, 0x7e0, None): [b'FAKE-1\\x00'],
    (Ecu.abs, 0x7b0, None): [b'FAKE-2'],
    (Ecu.eps, 0x7a1, None): [b'FAKE-3'],
    (Ecu.fwdCamera, 0x750, 0x6d): [b'FAKE-4'],
  },
  CAR.FAKE_TWO: {
    (Ecu.engine, 0x7e0, None): [b'FAKE-5'],
    (Ecu.srs, 0x18da58f1, None): [b'FAKE-6'],
  },
}
'''


@pytest.fixture
def checkout(tmp_path: Path) -> Path:
    car = tmp_path / "opendbc-master" / "opendbc" / "car"
    (car / "fakebrand").mkdir(parents=True)
    (car / "body").mkdir()
    (car / "fw_query_definitions.py").write_text("# marker\n", encoding="utf-8")
    (car / "fakebrand" / "values.py").write_text(VALUES, encoding="utf-8")
    (car / "fakebrand" / "fingerprints.py").write_text(FINGERPRINTS, encoding="utf-8")
    (car / "body" / "values.py").write_text("class CAR(Platforms):\n  BODY = X([CarDocs('comma body')])\n", encoding="utf-8")
    (tmp_path / "opendbc-master" / "pyproject.toml").write_text('[project]\nversion = "0.3.1"\n', encoding="utf-8")
    return tmp_path / "opendbc-master"


def _load(tree: Path, name: str):
    return json.loads((tree / name).read_text(encoding="utf-8"))


def _build(checkout: Path, out: Path) -> tuple[dict, Path]:
    [report] = opendbc.import_opendbc(checkout, out)
    assert report["errors"] == [], report
    return report, out / "opendbc-fakebrand"


def test_brands_skip_comma_body(checkout):
    assert opendbc.list_brands(checkout) == ["fakebrand"]


def test_addressing_follows_opendbc_rx_rules(checkout, tmp_path):
    report, tree = _build(checkout, tmp_path / "out")
    ecus = {e["id"]: e for e in _load(tree, "ecus.json")}
    # engine: only the default-offset query covers it -> 0x7e0 + 8
    assert (ecus["engine-7e0"]["request_id"], ecus["engine-7e0"]["response_id"]) == (0x7E0, 0x7E8)
    # abs: two queries with offsets 0x8 and 0x20 disagree -> response left null and reported
    assert ecus["abs-7b0"]["request_id"] == 0x7B0 and ecus["abs-7b0"]["response_id"] is None
    assert any(c.startswith("abs-7b0") for c in report["conflicts"])
    # eps: its own query (-0x10) plus the comprehension query whose whitelist cannot be resolved (0x8) -> null
    assert ecus["eps-7a1"]["response_id"] is None
    # 29-bit: last two bytes swapped, extended
    srs = ecus["srs-18da58f1"]
    assert srs["is_extended"] and srs["response_id"] == 0x18DAF158
    # hvac only in extra_ecus: no query whitelists it, the unresolved one counts for all -> 0x8
    assert ecus["hvac-7b0"]["response_id"] == 0x7B8
    # functional address is never an ECU
    assert not any(e.endswith("-7df") for e in ecus)


def test_sub_addressed_ecu_keeps_ids_in_topology_only(checkout, tmp_path):
    _, tree = _build(checkout, tmp_path / "out")
    cam = {e["id"]: e for e in _load(tree, "ecus.json")}["fwdCamera-750-6d"]
    assert cam["request_id"] is None and cam["response_id"] is None
    nodes = {n["ecu_id"]: n for net in _load(tree, "topology.json") for n in net["nodes"]}
    assert (nodes["fwdCamera-750-6d"]["request_id"], nodes["fwdCamera-750-6d"]["diag_address"]) == (0x750, 0x6D)


def test_topology_splits_11_and_29_bit(checkout, tmp_path):
    _, tree = _build(checkout, tmp_path / "out")
    nets = {n["id"]: n for n in _load(tree, "topology.json")}
    assert set(nets) == {"opendbc-diag-11bit", "opendbc-diag-29bit"}
    assert nets["opendbc-diag-29bit"]["is_extended"] and [n["ecu_id"] for n in nets["opendbc-diag-29bit"]["nodes"]] == ["srs-18da58f1"]
    assert all(n["confidence"] == "observed" and n["bitrate"] is None for n in nets.values())


def test_vehicles_one_row_per_year_with_platform_ecus(checkout, tmp_path):
    _, tree = _build(checkout, tmp_path / "out")
    rows = _load(tree, "vehicles.json")
    years = {(r["make"], r["model"]): sorted(x["year"] for x in rows if (x["make"], x["model"]) == (r["make"], r["model"]))
             for r in rows}
    assert years[("Toyota", "Fake One")] == [2019, 2020, 2021]
    assert years[("Lexus", "Fake One")] == [2020]
    assert years[("Skoda", "Fake Two")] == [2018, 2020, 2021]  # Škoda -> VIN decoder spelling
    assert years[("Ram", "1500")] == [2019, 2020]  # a numeric model is not a year
    toyota = next(r for r in rows if r["make"] == "Toyota")
    assert toyota["ecu_ids"] == ["abs-7b0", "engine-7e0", "eps-7a1", "fwdCamera-750-6d"]
    assert toyota["region"] == "asian" and toyota["source"].startswith(opendbc.LICENCE)


def test_manifest_is_low_priority_tier_0_and_validates(checkout, tmp_path):
    _, tree = _build(checkout, tmp_path / "out")
    man = _load(tree, "manifest.json")
    assert man["id"] == "opendbc-fakebrand" and man["version"] == "0.3.1"
    assert man["tier"] == 0 and man["priority"] == opendbc.DEFAULT_PRIORITY < 10
    assert man["match"]["makes"] == ["Lexus", "Ram", "Skoda", "Toyota"]
    assert man["match"]["regions"] == ["asian", "domestic", "european"]
    assert man["format_version"] == 2
    archive = tmp_path / "p.gseoem"
    build_package(tree, archive)
    result = validate_path(archive)
    assert result.ok, result.errors


def test_opendbc_is_never_imported(checkout, tmp_path, monkeypatch):
    # values.py imports modules that do not exist here; reading it as a syntax tree must still work
    import builtins
    real_import = builtins.__import__

    def guard(name, *args, **kwargs):
        if name.startswith("opendbc."):
            raise AssertionError(f"opendbc module {name} was imported")
        return real_import(name, *args, **kwargs)

    monkeypatch.setattr(builtins, "__import__", guard)
    _build(checkout, tmp_path / "out")


@pytest.mark.parametrize("text,expected", [
    ("Hyundai Ioniq 5 (Southeast Asia only) 2022-24", ("Hyundai", "Ioniq 5 (Southeast Asia only)", [2022, 2023, 2024])),
    ("Chevrolet Silverado 1500 2020-21", ("Chevrolet", "Silverado 1500", [2020, 2021])),
    ("Acura RDX 2016-18", ("Acura", "RDX", [2016, 2017, 2018])),
    ("comma body", None),
])
def test_parse_docs_name(text, expected):
    assert opendbc.parse_docs_name(text) == expected


def test_cli_import_opendbc(checkout, tmp_path, capsys):
    code = cli.main(["import-opendbc", "--opendbc", str(checkout), "--out", str(tmp_path / "cli"), "--priority", "3"])
    assert code == 0
    assert _load(tmp_path / "cli" / "opendbc-fakebrand", "manifest.json")["priority"] == 3
    assert "opendbc-fakebrand:" in capsys.readouterr().out


def test_unknown_brand_fails(checkout, tmp_path):
    [report] = opendbc.import_opendbc(checkout, tmp_path / "out", brands=["nope"])
    assert report["errors"]
