"""Format-2 sections (ADR-015 section 11) and the automotive commands: normalize, import-extended, import-topology.

All data here is synthetic. ``EXAMPLE``/``FAKE`` values are placeholders, not vehicle specs.
"""

from __future__ import annotations

import json
import os
import shutil
from pathlib import Path

import pytest

from oem_packager import automotive, cli, model, source
from oem_packager.package import PackageError, build_package, validate_path
from oem_packager.validate import validate_content

from .helpers import ecu, manifest, pid, valid_tree, write_json

TOOL_ROOT = Path(__file__).resolve().parents[1]
EXAMPLE_STAGING = TOOL_ROOT / "templates" / "extended" / "_example"
REPO_ROOT = TOOL_ROOT.parents[1]
PARITY_FIXTURE = REPO_ROOT / "tests" / "GseTechPro.Oem.Tests" / "TestData" / "example-format2.gseoem"


def _errors(man, content):
    return validate_content(man, content)[0]


def _v2(**overrides):
    return manifest(format_version=2, capabilities=["read_dtc", "ecu_coding", "actuator_test", "reset_services"],
                    **overrides)


def _write_gate(**extra):
    return {"safety_warning_refs": ["warn-1"], **extra}


# ------------------------------------------------------------------------------------------ validator


def test_extended_file_needs_format_two():
    errors = _errors(manifest(), {"ecus.json": [ecu()], "topology.json": []})
    assert any("needs format_version 2" in e for e in errors)


def test_format_two_sections_validate():
    content = {
        "ecus.json": [ecu()],
        "topology.json": [{"id": "n1", "kind": "can", "nodes": [{"ecu_id": "TCM", "request_id": 0x7E1}]}],
        "coding.json": [_write_gate(id="c1", ecu_id="TCM", name="Fake coding", did=0x0600, length_bytes=1,
                                    fields=[{"name": "Fake bit", "byte_index": 0, "bit_offset": 7, "bit_length": 1}])],
        "actuators.json": [_write_gate(id="a1", ecu_id="TCM", name="Fake test", method="routine", routine_id=0x0202)],
        "resets.json": [_write_gate(id="r1", ecu_id="TCM", name="Fake reset", purpose="ecu_reset", method="ecu_reset",
                                    reset_type=1)],
    }
    errors, warnings = validate_content(_v2(), content)
    assert errors == []
    assert not any("documentation only" in w for w in warnings)


@pytest.mark.parametrize("section,record,fragment", [
    ("topology.json", {"id": "n1", "nodes": [{"ecu_id": "NOPE"}]}, "unknown ECU id 'NOPE'"),
    ("topology.json", {"id": "n1", "kind": "pigeon"}, "unknown kind 'pigeon'"),
    ("topology.json", {"id": "n1", "confidence": "guess"}, "unknown confidence 'guess'"),
    ("coding.json", {"id": "c1", "ecu_id": "TCM", "name": "x", "did": 1, "length_bytes": 1,
                     "fields": [{"name": "far", "byte_index": 1, "bit_offset": 0, "bit_length": 1}]},
     "outside the 1-byte value"),
    ("coding.json", {"id": "c1", "ecu_id": "TCM", "name": "x", "safety_warning_refs": []}, "safety_warning_refs"),
    ("actuators.json", {"id": "a1", "ecu_id": "TCM", "name": "x", "method": "io_control", "did": 1, "routine_id": 2},
     "must not set routine_id"),
    ("actuators.json", {"id": "a1", "ecu_id": "TCM", "name": "x", "control_options": ["forever"]},
     "unknown control option 'forever'"),
    ("resets.json", {"id": "r1", "name": "x", "method": "ecu_reset", "reset_type": 1}, "needs an ecu_id"),
    ("resets.json", {"id": "r1", "ecu_id": "TCM", "name": "x", "method": "ecu_reset", "reset_type": 1,
                     "engine_state": "idling"}, "unknown engine_state 'idling'"),
    ("resets.json", {"id": "r1", "ecu_id": "TCM", "name": "x", "method": "ecu_reset", "reset_type": 1,
                     "emissions_related": "yes"}, "emissions_related must be"),
    ("resets.json", {"id": "r1", "ecu_id": "TCM", "name": "x", "method": "ecu_reset", "reset_type": 1,
                     "max_duration_seconds": 5}, "for routines only"),
    ("actuators.json", {"id": "a1", "ecu_id": "TCM", "name": "x", "engine_state": "idling"},
     "unknown engine_state 'idling'"),
    ("resets.json", {"id": "r1", "name": "x", "method": "procedure", "procedure_id": "none"}, "has no procedures/none.json"),
    ("resets.json", {"id": "r1", "ecu_id": "TCM", "name": "x", "method": "did_write", "did": 1, "data_hex": "zz"},
     "data_hex"),
])
def test_extended_rules_reject(section, record, fragment):
    if section != "topology.json":
        record = {"safety_warning_refs": ["warn-1"], **record}
    errors = _errors(_v2(), {"ecus.json": [ecu()], section: [record]})
    assert any(fragment in e for e in errors), errors


def test_write_section_needs_declared_capability():
    content = {"ecus.json": [ecu()], "coding.json": [_write_gate(id="c1", ecu_id="TCM", name="x")]}
    errors = _errors(manifest(format_version=2), content)
    assert any("requires capability 'ecu_coding'" in e for e in errors)


def test_unknown_identifier_is_documentation_only_warning():
    content = {"ecus.json": [ecu()], "actuators.json": [_write_gate(id="a1", ecu_id="TCM", name="x")]}
    errors, warnings = validate_content(_v2(), content)
    assert errors == []
    assert any("documentation only" in w for w in warnings)


# ------------------------------------------------------------------------------------------ normalize


def _extraction_tree(root: Path) -> Path:
    """A tree shaped like the CarOEM extraction output: region 'global', OEM transport tokens, a long PID id."""
    long_pid = "dop_auto_alignment_condition__lateral_acceleration_in_range___small_enough"
    write_json(root / "manifest.json", manifest(
        id="fake.auto", match={"makes": ["FakeMake"], "year_min": None, "year_max": None, "regions": ["global"],
                               "protocols": ["GMLAN_11"], "ecu_ids": []}))
    write_json(root / "ecus.json", [
        ecu(id="fake ecm #1", name="Fake ECM", request_id=0x7E0, response_id=0x7E8, protocols=["GMLAN_11"]),
        ecu(id="fake.tcm", name="Fake TCM", request_id=None, protocols=["GM_UDS_29"]),
    ])
    write_json(root / "dtcs.json", [])
    write_json(root / "pids.json", [pid(long_pid)])
    write_json(root / "services.json", [])
    write_json(root / "vehicles.json", [])
    (root / "fake.auto-0.1.0.gseoem").write_bytes(b"old build next to the tree")
    return root


def test_normalize_makes_extraction_tree_valid(tmp_path):
    src = _extraction_tree(tmp_path / "src")
    assert validate_path(src).errors  # the raw tree is refused, like the CarOEM ones

    report = automotive.normalize_tree(src, tmp_path / "out")
    assert report["errors"] == [], report["errors"]
    out = tmp_path / "out"
    man = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    assert man["match"]["regions"] == ["domestic", "asian", "european"]
    assert "heavy_duty" not in man["match"]["regions"]
    assert man["match"]["protocols"] == ["manufacturer"]
    assert man["format_version"] == 2  # transports were recorded in topology.json

    ecus = {e["id"]: e for e in json.loads((out / "ecus.json").read_text(encoding="utf-8"))}
    assert "fake.tcm" in ecus and ecus["fake.tcm"]["protocols"] == ["uds"]
    fixed = [k for k in ecus if k.startswith("fake_ecm_1_")]
    assert fixed and "raw id 'fake ecm #1'" in ecus[fixed[0]]["source"]

    pids = json.loads((out / "pids.json").read_text(encoding="utf-8"))
    assert len(pids[0]["id"]) <= 64 and "raw id" in pids[0]["source"]

    nets = {n["transport"]: n for n in json.loads((out / "topology.json").read_text(encoding="utf-8"))}
    assert set(nets) == {"GMLAN_11", "GM_UDS_29"}
    assert nets["GMLAN_11"]["kind"] is None  # the token does not say which bus it is
    assert nets["GMLAN_11"]["nodes"][0]["ecu_id"] == fixed[0]
    assert nets["GMLAN_11"]["nodes"][0]["request_id"] == 0x7E0

    build_package(out, tmp_path / "x.gseoem")
    assert validate_path(tmp_path / "x.gseoem").ok
    assert (src / "fake.auto-0.1.0.gseoem").read_bytes() == b"old build next to the tree"  # input untouched


def test_normalize_unknown_token_writes_nothing(tmp_path):
    src = _extraction_tree(tmp_path / "src")
    ecus = json.loads((src / "ecus.json").read_text(encoding="utf-8"))
    ecus[1]["protocols"] = ["MYSTERY_BUS"]
    write_json(src / "ecus.json", ecus)
    with pytest.raises(PackageError, match="MYSTERY_BUS"):
        automotive.normalize_tree(src, tmp_path / "out")
    assert not (tmp_path / "out").exists()

    report = automotive.normalize_tree(src, tmp_path / "out", protocol_map={"MYSTERY_BUS": "manufacturer"})
    assert report["errors"] == []


def test_normalize_region_override_and_no_topology(tmp_path):
    src = _extraction_tree(tmp_path / "src")
    report = automotive.normalize_tree(src, tmp_path / "out", regions=["european"], transport_topology=False)
    assert report["errors"] == []
    man = json.loads((tmp_path / "out" / "manifest.json").read_text(encoding="utf-8"))
    assert man["match"]["regions"] == ["european"]
    assert man["format_version"] == 1
    assert not (tmp_path / "out" / "topology.json").exists()


def test_normalize_refuses_in_place(tmp_path):
    src = _extraction_tree(tmp_path / "src")
    with pytest.raises(PackageError, match="different folder"):
        automotive.normalize_tree(src, src)


# ------------------------------------------------------------------------------------ import-extended


def test_import_extended_example_builds(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    report = automotive.import_extended(EXAMPLE_STAGING, tree, add_missing_ecus=True)
    assert report["errors"] == [], report["errors"]
    man = json.loads((tree / "manifest.json").read_text(encoding="utf-8"))
    assert man["format_version"] == 2
    assert {"ecu_coding", "actuator_test", "reset_services"} <= set(man["capabilities"])
    coding = json.loads((tree / "coding.json").read_text(encoding="utf-8"))
    assert coding[0]["fields"][1]["choices"][2] == {"value": 2, "name": "variant 2"}
    build_package(tree, tmp_path / "x.gseoem")
    assert validate_path(tmp_path / "x.gseoem").counts["networks"] == 2


def test_import_extended_without_ecus_reports_errors(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    report = automotive.import_extended(EXAMPLE_STAGING, tree)
    assert any("unknown ECU id 'example-bcm'" in e for e in report["errors"])


def test_import_extended_upserts_by_id(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    automotive.import_extended(EXAMPLE_STAGING, tree, add_missing_ecus=True)
    staging = tmp_path / "staging"
    staging.mkdir()
    shutil.copy(EXAMPLE_STAGING / "resets.csv", staging / "resets.csv")
    text = (staging / "resets.csv").read_text(encoding="utf-8").replace("EXAMPLE engine module reset", "Renamed")
    (staging / "resets.csv").write_text(text, encoding="utf-8")
    report = automotive.import_extended(staging, tree)
    assert report["summary"]["resets.json"] == {"added": 0, "replaced": 2}
    resets = json.loads((tree / "resets.json").read_text(encoding="utf-8"))
    assert any(r["name"] == "Renamed" for r in resets)


def test_import_extended_rejects_bad_cell(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    staging = tmp_path / "staging"
    staging.mkdir()
    (staging / "networks.csv").write_text("network_id,bitrate\nn1,fast\n", encoding="utf-8")
    with pytest.raises(PackageError, match="networks.csv line 2: bitrate 'fast'"):
        automotive.import_extended(staging, tree)


# ------------------------------------------------------------------------------------ import-topology


def test_import_topology_ford_ids(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    csv_path = tmp_path / "ecus.csv"
    csv_path.write_text(
        "platform,id,moduletype,baud,spec_version,bit_len,accept_mask,addressing,can_request,can_response\n"
        "FAKE_P1,ABS_FAKE,ABS,500K,2,17,0xFFFF,physical,0x760,0x768\n"
        "FAKE_P1,BCM_FAKE,BCM,125K,2,17,0xFFFF,physical,0x726,0x72E\n"
        "FAKE_P2,ABS_FAKE,ABS,500K,2,17,0xFFFF,physical,0x760,0x768\n", encoding="utf-8")
    report = automotive.import_topology("ford-ids-ecus", csv_path, tree, add_missing_ecus=True, platforms=["FAKE_P1"])
    assert report["errors"] == [], report["errors"]
    nets = {n["id"]: n for n in json.loads((tree / "topology.json").read_text(encoding="utf-8"))}
    assert set(nets) == {"FAKE_P1.500K", "FAKE_P1.125K"}
    assert nets["FAKE_P1.500K"]["bitrate"] == 500000 and nets["FAKE_P1.500K"]["confidence"] == "source"
    node = nets["FAKE_P1.500K"]["nodes"][0]
    assert (node["ecu_id"], node["request_id"], node["response_id"]) == ("FAKE_P1.ABS_FAKE", 0x760, 0x768)


def test_import_topology_vw_style(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    csv_path = tmp_path / "can_topology.csv"
    csv_path.write_text("Topology,ModuleAddressHex,PhysReq,PhysResp\n"
                        "99-Fake Car,0x01,0x7F1,0x7F9\n99-Fake Car,0x19,0x7F2,0x7FA\n", encoding="utf-8")
    report = automotive.import_topology("vw-can-topology", csv_path, tree, add_missing_ecus=True)
    assert report["errors"] == [], report["errors"]
    net = json.loads((tree / "topology.json").read_text(encoding="utf-8"))[0]
    assert net["confidence"] == "unverified" and net["platforms"] == ["99-Fake Car"]
    assert [n["diag_address"] for n in net["nodes"]] == [0x01, 0x19]
    assert net["nodes"][1]["ecu_id"] == "addr_19"


def test_import_topology_missing_column(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    csv_path = tmp_path / "x.csv"
    csv_path.write_text("Topology,PhysReq\nA,0x700\n", encoding="utf-8")
    with pytest.raises(PackageError, match="missing column"):
        automotive.import_topology("vw-can-topology", csv_path, tree)


# ------------------------------------------------------------------------------------------ merge, CLI


def test_merge_carries_sections(tmp_path):
    a = valid_tree(tmp_path / "a")
    automotive.import_extended(EXAMPLE_STAGING, a, add_missing_ecus=True)
    b = valid_tree(tmp_path / "b", id="synthetic.b")
    source.merge_trees([a, b], tmp_path / "m", package_id="merged", name="Merged", version="0.1.0", make="FakeMake",
                       region="european", priority=1, source_text="synthetic")
    man = json.loads((tmp_path / "m" / "manifest.json").read_text(encoding="utf-8"))
    assert man["format_version"] == 2
    assert len(json.loads((tmp_path / "m" / "resets.json").read_text(encoding="utf-8"))) == 2


def test_format_one_tree_never_gets_sections(tmp_path):
    tree = valid_tree(tmp_path / "tree")
    out = tmp_path / "x.gseoem"
    build_package(tree, out)
    report = validate_path(out)
    assert report.manifest["format_version"] == 1
    assert report.counts["networks"] == 0


def test_cli_normalize_exit_codes(tmp_path, capsys):
    src = _extraction_tree(tmp_path / "src")
    assert cli.main(["normalize", "--src", str(src), "--out", str(tmp_path / "out"), "--region", "domestic"]) == 0
    assert cli.main(["normalize", "--src", str(src), "--out", str(tmp_path / "o2"), "--protocol-map", "bad"]) == 2
    assert "topology.json: network" in capsys.readouterr().out


# ------------------------------------------------------------------------------------- C# parity fixture


def build_parity_fixture(work: Path, out: Path) -> Path:
    """The format-2 package the C# loader test opens (OemExtendedSectionsTests.PythonBuiltFixture_Loads)."""
    tree = valid_tree(work / "tree", id="example.format2", name="Example format 2 package (fake data)",
                      match={"makes": ["ExampleMake"], "year_min": None, "year_max": None,
                             "regions": ["european"], "protocols": ["uds"], "ecu_ids": []})
    report = automotive.import_extended(EXAMPLE_STAGING, tree, add_missing_ecus=True)
    assert report["errors"] == [], report["errors"]
    build_package(tree, out)
    return out


def test_parity_fixture_is_current(tmp_path):
    """The committed fixture must equal a fresh deterministic build. Set GSE_REGEN_PARITY=1 to rewrite it."""
    fresh = build_parity_fixture(tmp_path, tmp_path / "example-format2.gseoem")
    if os.environ.get("GSE_REGEN_PARITY") == "1":
        PARITY_FIXTURE.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(fresh, PARITY_FIXTURE)
    assert PARITY_FIXTURE.is_file(), "run with GSE_REGEN_PARITY=1 to create the fixture"
    assert PARITY_FIXTURE.read_bytes() == fresh.read_bytes(), "fixture is stale: rerun with GSE_REGEN_PARITY=1"


# ------------------------------------------------------------------------------------- make, combine


def test_normalize_make_and_priority(tmp_path):
    src = _extraction_tree(tmp_path / "src")
    report = automotive.normalize_tree(src, tmp_path / "out", makes=["FakeBrandA", " FakeBrandB "], priority=20)
    assert report["errors"] == []
    man = json.loads((tmp_path / "out" / "manifest.json").read_text(encoding="utf-8"))
    assert man["match"]["makes"] == ["FakeBrandA", "FakeBrandB"]
    assert man["priority"] == 20
    with pytest.raises(PackageError, match="--make"):
        automotive.normalize_tree(src, tmp_path / "o2", makes=["  "])


def _valid(root: Path, pkg_id: str, dtcs: list[dict], pids: list[dict] | None = None, ecus: list[dict] | None = None):
    tree = valid_tree(root, id=pkg_id)
    write_json(tree / "dtcs.json", dtcs)
    if pids is not None:
        write_json(tree / "pids.json", pids)
    if ecus is not None:
        write_json(tree / "ecus.json", ecus)
    return tree


def test_combine_merges_and_leaves_disagreement_null(tmp_path):
    from .helpers import dtc
    a = _valid(tmp_path / "a", "fake.a", [dtc("P0001", "Fake text A", numeric_code="1"), dtc("P0002", None)],
               pids=[pid("p1", name="Fake speed")])
    b = _valid(tmp_path / "b", "fake.b", [dtc("p0001", "Fake text B", numeric_code="1"), dtc("P0002", "Fake filled"),
                                          dtc("B0003", "Fake body")],
               pids=[pid("p1", name="Fake other name")], ecus=[ecu(id="BCM", name="Fake BCM")])
    report = automotive.combine_trees([a, b], tmp_path / "out", package_id="fake.combined", name="Fake combined",
                                      version="0.1.0", makes=["FakeMake"])
    assert report["errors"] == [], report["errors"]
    out = tmp_path / "out"
    dtcs = {d["display_code"].upper(): d for d in json.loads((out / "dtcs.json").read_text(encoding="utf-8"))}
    assert set(dtcs) == {"P0001", "P0002", "B0003"}
    assert dtcs["P0001"]["description"] is None and dtcs["P0001"]["numeric_code"] == "1"
    assert dtcs["P0002"]["description"] == "Fake filled"
    assert any("P0001" in c and "left null" in c for c in report["conflicts"])
    pids = json.loads((out / "pids.json").read_text(encoding="utf-8"))
    assert len(pids) == 2 and {p["name"] for p in pids} == {"Fake speed", "Fake other name"}
    ecus = {e["id"] for e in json.loads((out / "ecus.json").read_text(encoding="utf-8"))}
    assert ecus == {"TCM", "BCM"}
    man = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
    assert man["match"]["makes"] == ["FakeMake"] and man["format_version"] == 1
    build_package(out, tmp_path / "x.gseoem")
    assert validate_path(tmp_path / "x.gseoem").ok


def test_combine_note_keeps_first_wording_and_notes_the_other(tmp_path):
    from .helpers import dtc
    a = _valid(tmp_path / "a", "fake.a", [dtc("P0001", "Fake text A"), dtc("P0002", "Same")])
    b = _valid(tmp_path / "b", "fake.b", [dtc("P0001", "Fake text B"), dtc("P0002", "Same")])
    report = automotive.combine_trees([a, b], tmp_path / "out", package_id="fake.n", name="N", version="0.1.0",
                                      text_conflicts="note")
    assert report["errors"] == [] and report["counts"]["dtc_text_noted"] == 1
    assert report["counts"]["dtc_text_conflicts"] == 0
    dtcs = {d["display_code"]: d for d in json.loads((tmp_path / "out" / "dtcs.json").read_text(encoding="utf-8"))}
    assert dtcs["P0001"]["description"] == "Fake text A (fake.b wording: Fake text B)"
    assert dtcs["P0002"]["description"] == "Same"
    c = _valid(tmp_path / "c", "fake.c", [dtc("P0001", "fake text a"), dtc("P0002", "Other")])
    automotive.combine_trees([a, b, c], tmp_path / "out3", package_id="fake.n3", name="N", version="0.1.0",
                             text_conflicts="note")
    dtcs = {d["display_code"]: d for d in json.loads((tmp_path / "out3" / "dtcs.json").read_text(encoding="utf-8"))}
    # A third source repeating the lead wording (any case) adds no note.
    assert dtcs["P0001"]["description"] == "Fake text A (fake.b wording: Fake text B)"
    assert dtcs["P0002"]["description"] == "Same (fake.c wording: Other)"
    with pytest.raises(PackageError, match="text_conflicts"):
        automotive.combine_trees([a, b], tmp_path / "o", package_id="x", name="x", version="0.1.0",
                                 text_conflicts="pick")


def test_combine_carries_sections_and_refuses_invalid_input(tmp_path):
    from .helpers import dtc
    a = _valid(tmp_path / "a", "fake.a", [dtc("P0001")])
    automotive.import_extended(EXAMPLE_STAGING, a, add_missing_ecus=True)
    b = _valid(tmp_path / "b", "fake.b", [dtc("P0002")])
    report = automotive.combine_trees([a, b], tmp_path / "out", package_id="fake.c", name="C", version="0.1.0")
    assert report["errors"] == []
    man = json.loads((tmp_path / "out" / "manifest.json").read_text(encoding="utf-8"))
    assert man["format_version"] == 2 and "ecu_coding" in man["capabilities"]
    assert man["name"] == "C"  # the extended-section loop once overwrote the name argument

    # An input that matches any protocol keeps the combined package open to any protocol.
    for tree, protocols in ((a, ["uds"]), (b, [])):
        mp = tree / "manifest.json"
        m = json.loads(mp.read_text(encoding="utf-8"))
        m["match"]["protocols"] = protocols
        mp.write_text(json.dumps(m), encoding="utf-8")
    automotive.combine_trees([a, b], tmp_path / "out2", package_id="fake.c2", name="C2", version="0.1.0")
    m2 = json.loads((tmp_path / "out2" / "manifest.json").read_text(encoding="utf-8"))
    assert m2["match"]["protocols"] == []

    bad = _extraction_tree(tmp_path / "bad")
    with pytest.raises(PackageError, match="run normalize first"):
        automotive.combine_trees([a, bad], tmp_path / "o2", package_id="x", name="x", version="0.1.0")
    with pytest.raises(PackageError, match="at least two"):
        automotive.combine_trees([a], tmp_path / "o3", package_id="x", name="x", version="0.1.0")
