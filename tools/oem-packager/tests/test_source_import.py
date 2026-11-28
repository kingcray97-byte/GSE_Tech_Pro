"""Family import and merge through the same code path as the CLI, with fake parsers (no Reference/)."""

from __future__ import annotations

import json
from pathlib import Path

from oem_packager import model, source
from oem_packager.package import build_package, validate_path


class FakeBin:
    STRINGS: list[str] = []
    PROTOCOLS: list[str] = ["J1939"]

    def __init__(self, path):
        self.path = path
        self.strings = [{"value": v} for v in self.STRINGS]
        self.protocols = list(self.PROTOCOLS)


class FakeEn:
    STRINGS: list[str] = []

    def __init__(self, path):
        self.path = path
        self.strings = [{"value": v} for v in self.STRINGS]


def _parsers(bin_strings, en_strings, protocols=("J1939",)):
    class B(FakeBin):
        STRINGS = list(bin_strings)
        PROTOCOLS = list(protocols)

    class E(FakeEn):
        STRINGS = list(en_strings)

    return B, E


def test_import_writes_tier0_tree_with_placeholder_tcm_and_no_services(tmp_path: Path):
    bin_strings = ["DP_1941_Trans_Input_Shaft_Speed", "%.0f", "%.0f", "POWERTRAIN_DTC", "P0122"]
    en_strings = ["Pedal Position Sensor Circuit Low Voltage", "P0122"]
    out = tmp_path / "fam"
    report = source.import_nexiq(
        bin_path=Path("Fake_Gen_3.BIN"), en_path=Path("Fake_Gen_3.EN"), out_dir=out,
        package_id="fake.gen3", name="Fake Gen 3", version="0.1.0", make="Allison",
        region="heavy_duty", priority=10, parsers=_parsers(bin_strings, en_strings),
    )
    assert report["tier"] == 0
    manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    assert manifest["tier"] == 0
    assert manifest["match"]["protocols"] == ["j1939"]
    assert manifest["match"]["makes"] == ["Allison"]
    assert manifest["files"] == []
    assert "TODO: needs spec from manual" in manifest["coverage_note"]

    ecus = json.loads((out / "ecus.json").read_text(encoding="utf-8"))
    assert [e["id"] for e in ecus] == ["TCM"]
    assert ecus[0]["request_id"] is None and ecus[0]["protocols"] == ["j1939"]

    dtcs = json.loads((out / "dtcs.json").read_text(encoding="utf-8"))
    assert dtcs[0]["display_code"] == "P0122"
    assert dtcs[0]["description"] == "Pedal Position Sensor Circuit Low Voltage"
    assert dtcs[0]["system"] == "powertrain"  # the BIN carries a POWERTRAIN_DTC group label

    assert json.loads((out / "services.json").read_text(encoding="utf-8")) == []
    vehicles = json.loads((out / "vehicles.json").read_text(encoding="utf-8"))
    assert [(v["make"], v["model"], v["year"]) for v in vehicles] == [("Allison", "Fake Gen 3", None)]
    assert (out / "import_report.json").is_file()


def test_pid_units_absent_keeps_tier_zero(tmp_path: Path):
    report = source.import_nexiq(
        bin_path=Path("x.BIN"), en_path=None, out_dir=tmp_path / "t", package_id="x.y", name="X", version="0.1.0",
        make="Allison", region="heavy_duty", priority=1,
        parsers=_parsers(["PID_1927_ENGINE_SPEED", "%u", "%u"], []),
    )
    assert report["stats"]["pid_total"] == 1
    assert report["stats"]["pid_units"] == 0
    assert report["tier"] == 0


def test_merge_keeps_one_row_per_display_code_and_records_conflicts_as_null(tmp_path: Path):
    fam_a = source.import_nexiq(
        bin_path=Path("a.BIN"), en_path=Path("a.EN"), out_dir=tmp_path / "a", package_id="fam.a", name="A",
        version="0.1.0", make="Allison", region="heavy_duty", priority=1,
        parsers=_parsers(["P0122"], ["Alpha beta gamma", "P0122", "P0999"]),
    )
    fam_b = source.import_nexiq(
        bin_path=Path("b.BIN"), en_path=Path("b.EN"), out_dir=tmp_path / "b", package_id="fam.b", name="B",
        version="0.1.0", make="Allison", region="heavy_duty", priority=1,
        parsers=_parsers([], ["Delta epsilon zeta", "P0122", "P0999", "Other words here", "P0999"]),
    )
    assert fam_a["stats"]["dtc_total"] == 2
    merged = source.merge_trees(
        [tmp_path / "a", tmp_path / "b"], tmp_path / "m", package_id="fam", name="Merged", version="0.1.0",
        make="Allison", region="heavy_duty", priority=1, source_text="synthetic",
    )
    dtcs = {d["display_code"]: d for d in json.loads((tmp_path / "m" / "dtcs.json").read_text(encoding="utf-8"))}
    assert sorted(dtcs) == ["P0122", "P0999"]  # keyed by display code, one row each
    assert dtcs["P0122"]["description"] is None  # different wording in the two families -> null
    assert merged["conflicts_left_null"] and "P0122" in merged["conflicts_left_null"][0]
    assert (tmp_path / "m" / "COVERAGE.md").is_file()
    coverage = (tmp_path / "m" / "COVERAGE.md").read_text(encoding="utf-8")
    assert "conflicting" in coverage.lower()


def test_imported_tree_validates_and_builds(tmp_path: Path):
    source.import_nexiq(
        bin_path=Path("z.BIN"), en_path=Path("z.EN"), out_dir=tmp_path / "t", package_id="z.gen", name="Z",
        version="0.1.0", make="Allison", region="heavy_duty", priority=1,
        parsers=_parsers(["P0122"], ["Pedal Position Sensor Circuit Low Voltage", "P0122"]),
    )
    assert validate_path(tmp_path / "t").ok  # source tree: schema-valid, hashes not yet computed
    result = build_package(tmp_path / "t", tmp_path / "z.gseoem")
    assert result["entries"] == 6
    assert validate_path(tmp_path / "z.gseoem").ok