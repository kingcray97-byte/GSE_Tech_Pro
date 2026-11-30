"""ODX/PDX import (import-pdx): synthetic packages that always run, plus the real vendor coverage check.

The synthetic ODX is written here, so nothing reads Reference/ except the last test, which skips when that folder is
absent. The real test asserts counts measured on 2026-11-28 (paccar.pdx: 1466 DTCs, 805 data objects).
"""

from __future__ import annotations

import importlib.util
import json
import zipfile
from pathlib import Path

import pytest

from oem_packager import odx, package, pdx_import, reference
from oem_packager.package import PackageError, build_package, validate_path

TOOL_DIR = Path(__file__).resolve().parents[1]
XSI = 'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"'


def _dtc(code, numeric, text=None):
    text_xml = f"<TEXT>{text}</TEXT>" if text is not None else f"<TEXT>{code}</TEXT>"
    return (f'<DTC ID="x.{code}"><SHORT-NAME>DTC_{code}</SHORT-NAME>'
            f"<TROUBLE-CODE>{numeric}</TROUBLE-CODE><DISPLAY-TROUBLE-CODE>{code}</DISPLAY-TROUBLE-CODE>"
            f"{text_xml}</DTC>")


def _dop(name, bits=8, coded=None):
    limits = ""
    if coded is not None:
        limits = ("<INTERNAL-CONSTR>"
                  f'<LOWER-LIMIT INTERVAL-TYPE="CLOSED">{coded[0]}</LOWER-LIMIT>'
                  f'<UPPER-LIMIT INTERVAL-TYPE="CLOSED">{coded[1]}</UPPER-LIMIT>'
                  "</INTERNAL-CONSTR>")
    return (f'<DATA-OBJECT-PROP ID="x.dop.{name}"><SHORT-NAME>{name}</SHORT-NAME>'
            "<COMPU-METHOD><CATEGORY>IDENTICAL</CATEGORY></COMPU-METHOD>"
            '<DIAG-CODED-TYPE BASE-DATA-TYPE="A_UINT32" xsi:type="STANDARD-LENGTH-TYPE">'
            f"<BIT-LENGTH>{bits}</BIT-LENGTH></DIAG-CODED-TYPE>"
            '<PHYSICAL-TYPE BASE-DATA-TYPE="A_UINT32" />' + limits + "</DATA-OBJECT-PROP>")


def module_xml(container_id, short, dtcs=(), dops=(), protocol=None):
    dtc_xml = "".join(_dtc(*d) for d in dtcs)
    dop_xml = "".join(_dop(*d[:2], **({"coded": d[2]} if len(d) > 2 else {})) for d in dops)
    sdg = (f'<SDGS><SDG SI="PROTOCOL"><SD SI="PROTOCOL">{protocol}</SD></SDG></SDGS>' if protocol else "")
    return (
        '<?xml version="1.0" encoding="UTF-8" standalone="no" ?>\n'
        f'<ODX MODEL-VERSION="2.2.0" {XSI}>'
        f'<DIAG-LAYER-CONTAINER ID="{container_id}"><SHORT-NAME>{short}</SHORT-NAME>'
        f'<ECU-SHARED-DATAS><ECU-SHARED-DATA ID="{container_id}.raw"><SHORT-NAME>{short}</SHORT-NAME>'
        "<DIAG-DATA-DICTIONARY-SPEC>"
        '<DTC-DOPS><DTC-DOP ID="d"><SHORT-NAME>d</SHORT-NAME>'
        '<DIAG-CODED-TYPE BASE-DATA-TYPE="A_UINT32" xsi:type="STANDARD-LENGTH-TYPE"><BIT-LENGTH>24</BIT-LENGTH>'
        "</DIAG-CODED-TYPE>"
        '<PHYSICAL-TYPE BASE-DATA-TYPE="A_UINT32" /><COMPU-METHOD><CATEGORY>IDENTICAL</CATEGORY></COMPU-METHOD>'
        f"<DTCS>{dtc_xml}</DTCS></DTC-DOP></DTC-DOPS>"
        f"<DATA-OBJECT-PROPS>{dop_xml}</DATA-OBJECT-PROPS>"
        "</DIAG-DATA-DICTIONARY-SPEC>" + sdg +
        "</ECU-SHARED-DATA></ECU-SHARED-DATAS></DIAG-LAYER-CONTAINER></ODX>"
    )


def index_xml(names):
    files = "".join(
        f'<FILE CREATION-DATE="2026-11-27T17:07:38" MIME-TYPE="application/x-asam.odx.odx-d">{n}</FILE>'
        for n in names)
    return ('<?xml version="1.0" encoding="UTF-8"?>\n'
            f'<CATALOG {XSI} F-DTD-VERSION="ODX-2.2.0"><SHORT-NAME>odx_database</SHORT-NAME>'
            '<ABLOCKS><ABLOCK UPD="UNCHANGED"><SHORT-NAME>diagnostic_data</SHORT-NAME>'
            f"<FILES>{files}</FILES></ABLOCK></ABLOCKS></CATALOG>")


def make_pdx(path: Path, modules: dict, index_names=None) -> Path:
    names = list(modules) if index_names is None else index_names
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as zf:
        zf.writestr("index.xml", index_xml(names))
        for name, data in modules.items():
            zf.writestr(name, data)
    return path


def make_folder(path: Path, modules: dict) -> Path:
    path.mkdir(parents=True, exist_ok=True)
    (path / "index.xml").write_text(index_xml(list(modules)), encoding="utf-8")
    for name, data in modules.items():
        (path / name).write_text(data, encoding="utf-8")
    return path


def load(root: Path, name: str):
    return json.loads((root / name).read_text(encoding="utf-8"))


def run_import(pdx_paths, out, **overrides):
    kwargs = dict(package_id="synth", name="Synth", version="0.1.0", make="Acme", region="heavy_duty",
                  priority=5, protocols=[])
    kwargs.update(overrides)
    return pdx_import.import_pdx(pdx_paths=[Path(p) for p in pdx_paths], out_dir=Path(out), **kwargs)


def test_pdx_import_writes_tier0_package_that_validates_and_builds(tmp_path: Path):
    pdx = make_pdx(tmp_path / "synth.pdx", {"Synth.odx-d": module_xml(
        "Synth", "Synth",
        dtcs=[("P0122", 290), ("P0123", 291)],
        dops=[("PID_0001_ENGINE_SPEED", 16), ("PID_0002_COOLANT_TEMP", 8)],
        protocol="J1939",
    )})
    out = tmp_path / "src"
    report = run_import([pdx], out, protocols=["j1939"])

    assert report["tier"] == 0
    dtcs = load(out, "dtcs.json")
    assert [d["display_code"] for d in dtcs] == ["P0122", "P0123"]
    assert dtcs[0]["numeric_code"] == "290"  # integer in the file, decimal string in the contract
    assert dtcs[0]["description"] is None  # ODX TEXT only repeats the display code
    pids = load(out, "pids.json")
    assert [p["id"] for p in pids] == ["pid_0001_engine_speed", "pid_0002_coolant_temp"]
    assert [p["name"] for p in pids] == ["PID_0001_ENGINE_SPEED", "PID_0002_COOLANT_TEMP"]  # verbatim
    assert all(p["unit"] is None and p["scale"] is None for p in pids)
    ecus = load(out, "ecus.json")
    assert [(e["id"], e["name"], e["protocols"], e["request_id"]) for e in ecus] == [("Synth", "Synth", ["j1939"], None)]
    assert "J1939" in ecus[0]["source"]  # SDG protocol is recorded as text, not mapped
    vehicles = load(out, "vehicles.json")
    assert vehicles[0]["ecu_ids"] == ["Synth"] and vehicles[0]["make"] == "Acme"
    assert load(out, "services.json") == []
    manifest = load(out, "manifest.json")
    assert manifest["tier"] == 0 and manifest["match"]["protocols"] == ["j1939"]
    assert validate_path(out).ok
    built = build_package(out, tmp_path / "synth-0.1.0.gseoem")
    assert built["entries"] == 6
    assert validate_path(tmp_path / "synth-0.1.0.gseoem").ok


def test_extracted_folder_gives_the_same_records_as_the_pdx(tmp_path: Path):
    modules = {"Synth.odx-d": module_xml("Synth", "Synth", dtcs=[("P0122", 290)], dops=[("PID_0001_A", 8)])}
    pdx = make_pdx(tmp_path / "synth.pdx", modules)
    folder = make_folder(tmp_path / "synth_extracted", modules)
    a = run_import([pdx], tmp_path / "a")
    b = run_import([folder], tmp_path / "b")
    assert a["stats"]["dtc_total"] == b["stats"]["dtc_total"] == 1
    # DTC and PID records carry no file label, so they must match exactly; ECU source text names the input.
    assert load(tmp_path / "a", "dtcs.json") == load(tmp_path / "b", "dtcs.json")
    assert load(tmp_path / "a", "pids.json") == load(tmp_path / "b", "pids.json")
    assert [e["id"] for e in load(tmp_path / "a", "ecus.json")] == [e["id"] for e in load(tmp_path / "b", "ecus.json")]


def test_same_code_with_same_numeric_is_not_a_conflict(tmp_path: Path):
    a = make_pdx(tmp_path / "fam_a.pdx", {"A.odx-d": module_xml("A", "A", dtcs=[("P0122", 290)])})
    b = make_pdx(tmp_path / "fam_b.pdx", {"B.odx-d": module_xml("B", "B", dtcs=[("P0122", 290)])})
    report = run_import([a, b], tmp_path / "out")
    dtcs = load(tmp_path / "out", "dtcs.json")
    assert len(dtcs) == 1 and dtcs[0]["numeric_code"] == "290"
    assert report["conflicts_left_null"] == []


def test_dtc_dedupe_by_display_code_and_conflicts_left_null(tmp_path: Path):
    a = make_pdx(tmp_path / "fam_a.pdx", {"A.odx-d": module_xml(
        "A", "A", dtcs=[("P0122", 290, "Pedal low"), ("P0999", 5)])})
    b = make_pdx(tmp_path / "fam_b.pdx", {"B.odx-d": module_xml(
        "B", "B", dtcs=[("P0122", 291, "Pedal low voltage"), ("P0999", 5)])})
    report = run_import([a, b], tmp_path / "out")
    dtcs = {d["display_code"]: d for d in load(tmp_path / "out", "dtcs.json")}
    assert sorted(dtcs) == ["P0122", "P0999"]  # one row per display code
    assert dtcs["P0122"]["numeric_code"] is None and dtcs["P0122"]["description"] is None
    assert dtcs["P0999"]["numeric_code"] == "5"
    conflicts = report["conflicts_left_null"]
    assert any(c.startswith("P0122: numeric trouble code differs") for c in conflicts)
    assert any(c.startswith("P0122: ODX TEXT differs") for c in conflicts)


def test_pid_definition_conflict_omits_the_hint_and_is_reported(tmp_path: Path):
    a = make_pdx(tmp_path / "fam_a.pdx", {"A.odx-d": module_xml("A", "A", dops=[("PID_0001_X", 8)])})
    b = make_pdx(tmp_path / "fam_b.pdx", {"B.odx-d": module_xml("B", "B", dops=[("PID_0001_X", 16)])})
    report = run_import([a, b], tmp_path / "out")
    pids = load(tmp_path / "out", "pids.json")
    assert [p["name"] for p in pids] == ["PID_0001_X"]
    assert "hint omitted" in pids[0]["source"]
    assert any("PID_0001_X" in c and "differ across modules" in c for c in report["conflicts_left_null"])


def test_numeric_trouble_code_is_read_as_an_integer(tmp_path: Path):
    module = odx.parse_module(module_xml("A", "A", dtcs=[("P3750", 14160)]).encode("utf-8"), "a.odx-d")[0]
    assert module.dtcs[0].trouble_code == 14160
    assert isinstance(module.dtcs[0].trouble_code, int)
    assert module.dtcs[0].raw_trouble_code == "14160"
    make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml("A", "A", dtcs=[("P3750", 14160)])})
    run_import([tmp_path / "a.pdx"], tmp_path / "out")
    assert load(tmp_path / "out", "dtcs.json")[0]["numeric_code"] == "14160"


def test_non_integer_trouble_code_is_left_null_and_reported(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml("A", "A", dtcs=[("P0AAA", "0x3750")])})
    report = run_import([pdx], tmp_path / "out")
    assert load(tmp_path / "out", "dtcs.json")[0]["numeric_code"] is None
    assert report["non_integer_trouble_codes"] == ["P0AAA: TROUBLE-CODE '0x3750' is not an integer"]


def test_pid_names_are_parsed_and_ids_are_lowercase(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml(
        "A", "A", dops=[("PID_1380_4_4_ECM_SERIAL_NUMBER_SCALAR", 32), ("PID_0A_ECU_RELEASE_DATE", 8)])})
    run_import([pdx], tmp_path / "out")
    pids = {p["name"]: p for p in load(tmp_path / "out", "pids.json")}
    assert set(pids) == {"PID_1380_4_4_ECM_SERIAL_NUMBER_SCALAR", "PID_0A_ECU_RELEASE_DATE"}
    assert pids["PID_1380_4_4_ECM_SERIAL_NUMBER_SCALAR"]["id"] == "pid_1380_4_4_ecm_serial_number_scalar"
    assert "bit length 32" in pids["PID_1380_4_4_ECM_SERIAL_NUMBER_SCALAR"]["source"]


def test_anonymous_numeric_family_imports_cleanly_without_inventing_a_name(tmp_path: Path):
    pdx = make_pdx(tmp_path / "800023000000.pdx", {"CATENGINE.odx-d": module_xml(
        "CATENGINE", "CATENGINE", dops=[("PID_0011_ECU_PERSONALITY_MODULE", 8), ("PID_0A_ECU_RELEASE_DATE", 8)])})
    report = run_import([pdx], tmp_path / "out")
    assert report["stats"]["modules_anonymous"] == 1
    ecus = load(tmp_path / "out", "ecus.json")
    assert ecus[0]["name"] == "CATENGINE"  # the module's own SHORT-NAME, not a family name
    assert "numeric" in ecus[0]["source"]
    assert load(tmp_path / "out", "dtcs.json") == []
    assert validate_path(tmp_path / "out").ok


def test_identical_module_in_two_families_keeps_both_ecus_and_one_set_of_records(tmp_path: Path):
    same = module_xml("CATENGINE", "CATENGINE", dtcs=[("P0122", 290)], dops=[("PID_0011_X", 8)])
    a = make_pdx(tmp_path / "800023000000.pdx", {"CATENGINE.odx-d": same})
    b = make_pdx(tmp_path / "800024000000.pdx", {"CATENGINE.odx-d": same})
    report = run_import([a, b], tmp_path / "out")
    ids = [e["id"] for e in load(tmp_path / "out", "ecus.json")]
    assert ids == ["800023000000.CATENGINE", "800024000000.CATENGINE"]  # shared container id is qualified
    assert len(load(tmp_path / "out", "dtcs.json")) == 1  # records are deduplicated
    assert len(load(tmp_path / "out", "pids.json")) == 1
    assert len(report["identical_module_files"]) == 1


def test_malformed_xml_is_refused_with_the_file_name(tmp_path: Path):
    pdx = make_pdx(tmp_path / "bad.pdx", {"Bad.odx-d": "<ODX><DIAG-LAYER-CONTAINER ID='x'>"})
    with pytest.raises(PackageError) as exc:
        run_import([pdx], tmp_path / "out")
    assert "Bad.odx-d" in str(exc.value) and "malformed XML" in str(exc.value)
    assert not (tmp_path / "out").exists()


def test_missing_index_xml_is_refused_for_pdx_and_folder(tmp_path: Path):
    no_index = tmp_path / "noindex.pdx"
    with zipfile.ZipFile(no_index, "w") as zf:
        zf.writestr("Synth.odx-d", module_xml("Synth", "Synth"))
    with pytest.raises(PackageError, match="index.xml"):
        run_import([no_index], tmp_path / "out1")
    folder = tmp_path / "plain"
    folder.mkdir()
    (folder / "Synth.odx-d").write_text(module_xml("Synth", "Synth"), encoding="utf-8")
    with pytest.raises(PackageError, match="index.xml"):
        run_import([folder], tmp_path / "out2")


def test_index_listing_a_missing_module_is_refused(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"Real.odx-d": module_xml("Real", "Real")},
                   index_names=["Real.odx-d", "Ghost.odx-d"])
    with pytest.raises(PackageError, match="Ghost.odx-d"):
        run_import([pdx], tmp_path / "out")


def test_unsafe_index_name_is_refused(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"Real.odx-d": module_xml("Real", "Real")},
                   index_names=["../evil.odx-d"])
    with pytest.raises(PackageError, match="unsafe"):
        run_import([pdx], tmp_path / "out")


def test_non_odx_root_is_refused(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"Real.odx-d": "<CATALOG><SHORT-NAME>x</SHORT-NAME></CATALOG>"})
    with pytest.raises(PackageError, match="expected <ODX>"):
        run_import([pdx], tmp_path / "out")


def test_unlisted_odx_d_is_reported_and_not_imported(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {
        "Real.odx-d": module_xml("Real", "Real", dtcs=[("P0122", 290)]),
        "Extra.odx-d": module_xml("Extra", "Extra", dtcs=[("P9999", 1)]),
    }, index_names=["Real.odx-d"])
    report = run_import([pdx], tmp_path / "out")
    assert report["sources"][0]["unlisted_odx_d"] == ["Extra.odx-d"]
    assert [d["display_code"] for d in load(tmp_path / "out", "dtcs.json")] == ["P0122"]


def test_import_refuses_content_over_the_loader_limit(tmp_path: Path, monkeypatch):
    pdx = make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml("A", "A", dops=[("PID_0001_A", 8)])})
    monkeypatch.setattr(pdx_import, "MAX_ENTRY_BYTES", 50)
    with pytest.raises(PackageError, match="exceeds the loader size limits"):
        run_import([pdx], tmp_path / "out")
    assert not (tmp_path / "out").exists()


def test_build_refuses_an_oversize_entry_and_writes_nothing(tmp_path: Path, monkeypatch):
    pdx = make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml("A", "A", dtcs=[("P0122", 290)])})
    run_import([pdx], tmp_path / "src")
    monkeypatch.setattr(package, "MAX_ENTRY_BYTES", 50)
    with pytest.raises(PackageError, match="loader size limits"):
        build_package(tmp_path / "src", tmp_path / "out.gseoem")
    assert not (tmp_path / "out.gseoem").exists()


def test_tier_claim_the_content_cannot_support_is_rejected(tmp_path: Path):
    pdx = make_pdx(tmp_path / "a.pdx", {"A.odx-d": module_xml("A", "A", dops=[("PID_0001_A", 8)])})
    run_import([pdx], tmp_path / "src")
    manifest = load(tmp_path / "src", "manifest.json")
    manifest["tier"] = 1  # claims PID units, but ODX has none
    (tmp_path / "src" / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    report = validate_path(tmp_path / "src")
    assert not report.ok
    assert any("tier >= 1" in e for e in report.errors)


def test_package_id_and_protocol_are_checked_before_reading(tmp_path: Path):
    with pytest.raises(PackageError, match="package id"):
        run_import([tmp_path / "missing.pdx"], tmp_path / "out", package_id="Bad Id!")
    with pytest.raises(PackageError, match="unknown protocol"):
        run_import([tmp_path / "missing.pdx"], tmp_path / "out", protocols=["can"])


def test_helpers_keep_ids_and_descriptions_honest():
    assert odx.ecu_token("CATENGINE") == "CATENGINE"
    assert odx.ecu_token("CON") != "CON"  # reserved device name is hashed
    assert odx.genuine_description("P0122", "P0122", "290") is None
    assert odx.genuine_description("290", "P0122", "290") is None
    assert odx.genuine_description("Pedal low", "P0122", "290") == "Pedal low"


def test_inventory_script_reads_a_synthetic_coverage_folder(tmp_path: Path):
    coverage = tmp_path / "coverage"
    make_folder(coverage / "synth_extracted", {"Synth.odx-d": module_xml(
        "Synth", "Synth", dtcs=[("P0122", 290), ("P0123", 291)], dops=[("PID_0001_A", 8)])})
    spec = importlib.util.spec_from_file_location("inventory_coverage", TOOL_DIR / "scripts" / "inventory_coverage.py")
    inventory = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(inventory)
    out = tmp_path / "rows.csv"
    assert inventory.main(["--coverage-dir", str(coverage), "--out", str(out)]) == 0
    text = out.read_text(encoding="utf-8")
    assert "synth_extracted" in text and ",2,1," in text  # 2 DTCs, 1 PID
    assert inventory.main(["--coverage-dir", str(tmp_path / "absent")]) == 2


def test_real_paccar_pdx_matches_the_measured_counts(tmp_path: Path):
    paccar = reference.DEFAULT_REFERENCE_DIR / "output" / "coverage" / "paccar.pdx"
    if not paccar.is_file():
        pytest.skip("Reference/ is not present on this machine")
    report = run_import([paccar], tmp_path / "out", name="PACCAR ODX", make="PACCAR")
    assert report["stats"]["dtc_total"] == 1466  # measured 2026-11-28
    assert report["stats"]["pid_total"] == 805
    assert report["tier"] == 0
    assert validate_path(tmp_path / "out").ok
    assert any(d["display_code"] == "P3750" and d["numeric_code"] == "14160"
               for d in load(tmp_path / "out", "dtcs.json"))
