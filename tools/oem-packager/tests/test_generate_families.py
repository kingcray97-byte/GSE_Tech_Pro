"""generate-families: synthetic tables that always run, plus the real-Reference check that skips without Reference/.

Synthetic coverage folders are written here. Reference/ is read only by the last test, which skips when absent.
Folder modules are written as bytes, so their SHA-256 matches the same document inside a .pdx.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from oem_packager import cli, families, reference
from oem_packager.families import FamilyError
from oem_packager.package import validate_path
from tests.test_pdx_import import index_xml, make_pdx, module_xml

TOOL_DIR = Path(__file__).resolve().parents[1]


def _folder(path: Path, modules: dict) -> Path:
    """An extracted ODX folder, written byte for byte (no newline translation)."""
    path.mkdir(parents=True, exist_ok=True)
    (path / "index.xml").write_bytes(index_xml(list(modules)).encode("utf-8"))
    for name, data in modules.items():
        (path / name).write_bytes(data.encode("utf-8"))
    return path


def _family(fid, sources, makes, *, component=False, vehicles=(), suffix="with_dtcs", protocols=(), **extra):
    fam = {
        "id": fid, "name": f"{fid} synthetic", "version": "0.1.0", "priority": 10, "tier": 0,
        "output_dir": f"data/oem-packages/{fid}", "import_make": makes[0],
        "match": {"makes": list(makes), "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": list(protocols)},
        "sources": list(sources), "component_make": component, "applicability": "unverified",
        "vehicle_entries": list(vehicles),
        "coverage_specific": f"{fid} synthetic coverage statement.", "coverage_suffix": suffix,
        "basis": "synthetic test family",
    }
    fam.update(extra)
    return fam


def _table(families_list, source_root: Path, max_bytes: int = families.MAX_GENERATED_JSON_BYTES) -> dict:
    return {
        "schema_version": 1,
        "source_root": str(source_root),
        "coverage_note_suffixes": {
            "with_dtcs": "Tier 0 only: with-DTC suffix text.",
            "zero_dtc": "Tier 0 only: zero-DTC suffix text.",
        },
        "generator_rules": {"max_generated_json_bytes": max_bytes},
        "families": families_list,
    }


def _write_table(path: Path, table: dict) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(table, indent=2), encoding="utf-8")
    return path


def _vehicle(make, model_name):
    return {"year": None, "make": make, "model": model_name, "region": "heavy_duty", "engine": None,
            "ecu_ids": [], "source": f"synthetic component entry {model_name}"}


ACME_DOC = module_xml("AcmeShared", "AcmeShared", dtcs=[("P0122", 290), ("P0123", 291)],
                      dops=[("PID_0001_ENGINE_SPEED", 16), ("PID_0002_COOLANT", 8)])


@pytest.fixture
def coverage(tmp_path: Path) -> Path:
    root = tmp_path / "coverage"
    root.mkdir()
    make_pdx(root / "AcmeOne.pdx", {"AcmeShared.odx-d": ACME_DOC})
    _folder(root / "AcmeTwo_extracted", {"AcmeShared.odx-d": ACME_DOC})  # same document, second label
    make_pdx(root / "WidgetEx.pdx", {"WidgetEx.odx-d": module_xml(
        "WidgetEx", "WidgetEx", dtcs=[("P0300", 300), ("P0301", 301)], dops=[("PID_0300_WIDGET_TEMP", 8)])})
    make_pdx(root / "ZeroAbs.pdx", {"ZeroAbs.odx-d": module_xml(
        "ZeroAbs", "ZeroAbs", dops=[("PID_0001_WHEEL_SPEED", 16)])})
    return root


@pytest.fixture
def three_family_table(tmp_path: Path, coverage: Path) -> Path:
    fams = [
        _family("acme-trucks", ["AcmeOne", "AcmeTwo"], ["Acme", "Acme Trucks"]),
        _family("widget-engine", ["WidgetEx"], ["Widget"], component=True,
                vehicles=[_vehicle("Widget", "WidgetEx")]),
        _family("zero-abs", ["ZeroAbs"], ["ZeroAbs Brake"], component=True,
                vehicles=[_vehicle("ZeroAbs Brake", "ZeroAbs")], suffix="zero_dtc"),
    ]
    return _write_table(tmp_path / "table" / "families.json", _table(fams, coverage))


def _load(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def _tree_bytes(root: Path) -> dict[str, bytes]:
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in sorted(root.rglob("*")) if p.is_file()}


# ---------------------------------------------------------------------------
# Table and selection
# ---------------------------------------------------------------------------

def test_real_families_table_is_structurally_valid():
    table = families.load_table(families.resolve_path(families.DEFAULT_TABLE))
    assert len(table["families"]) == 20
    assert families.check_table(table) == []


def test_table_rejects_a_family_without_sources(tmp_path: Path, coverage: Path):
    bad = _family("broken", [], ["Broken"])
    path = _write_table(tmp_path / "families.json", _table([bad], coverage))
    with pytest.raises(FamilyError, match="sources must be unique plain module labels"):
        families.load_table(path)


def test_unknown_only_id_fails_clearly_and_writes_nothing(tmp_path: Path, three_family_table: Path):
    out = tmp_path / "out"
    with pytest.raises(FamilyError, match="unknown family id.*nope"):
        families.generate_families(families_path=three_family_table, only=["nope"], out_root=out)
    assert not out.exists()


# ---------------------------------------------------------------------------
# Three-family synthetic table: multi-make vehicle, component make, zero DTC
# ---------------------------------------------------------------------------

def test_three_family_table_builds_validating_packages(tmp_path: Path, three_family_table: Path):
    out = tmp_path / "out"
    results = families.generate_families(families_path=three_family_table, out_root=out)
    assert [r["id"] for r in results] == ["acme-trucks", "widget-engine", "zero-abs"]
    assert all(r["validate_ok"] for r in results)

    acme = out / "acme-trucks"
    manifest = _load(acme / "manifest.json")
    assert manifest["match"]["makes"] == ["Acme", "Acme Trucks"]  # multi-make: the whole list, not import_make
    assert manifest["match"]["year_min"] is None and manifest["match"]["year_max"] is None
    assert manifest["coverage_note"] == "acme-trucks synthetic coverage statement. Tier 0 only: with-DTC suffix text."
    assert [d["display_code"] for d in _load(acme / "dtcs.json")] == ["P0122", "P0123"]

    widget = out / "widget-engine"
    assert _load(widget / "vehicles.json") == [_vehicle("Widget", "WidgetEx")]  # table entries verbatim
    assert _load(widget / "manifest.json")["match"]["makes"] == ["Widget"]

    zero = out / "zero-abs"
    assert _load(zero / "dtcs.json") == []  # zero-DTC family builds, with an empty dtcs.json
    zero_manifest = _load(zero / "manifest.json")
    assert zero_manifest["capabilities"] == []  # no DTCs, so no read_dtc claim
    assert zero_manifest["coverage_note"].endswith("Tier 0 only: zero-DTC suffix text.")
    assert "Tier 0 only: zero-DTC suffix text." in (zero / "COVERAGE.md").read_text(encoding="utf-8")
    assert validate_path(zero / "zero-abs-0.1.0.gseoem").ok
    assert zero_manifest["tier"] == 0


def test_only_limits_the_run(tmp_path: Path, three_family_table: Path):
    out = tmp_path / "out"
    results = families.generate_families(families_path=three_family_table, only=["zero-abs"], out_root=out)
    assert [r["id"] for r in results] == ["zero-abs"]
    assert sorted(p.name for p in out.iterdir()) == ["zero-abs"]


def test_tier_claim_that_the_content_does_not_support_is_refused(tmp_path: Path, coverage: Path):
    fam = _family("acme-trucks", ["AcmeOne"], ["Acme"])
    fam["tier"] = 1  # no PID units exist, so tier 1 is not supported
    path = _write_table(tmp_path / "families.json", _table([fam], coverage))
    out = tmp_path / "out"
    with pytest.raises(FamilyError, match="table says tier 1 but the content supports tier 0"):
        families.generate_families(families_path=path, out_root=out)
    assert not out.exists()


def test_missing_source_refuses_the_whole_batch_and_names_the_family(tmp_path: Path, three_family_table: Path):
    table = _load(three_family_table)
    table["families"].append(_family("ghost", ["NoSuchModule"], ["Ghost"]))
    path = _write_table(tmp_path / "families2.json", table)
    out = tmp_path / "out"
    with pytest.raises(FamilyError) as info:
        families.generate_families(families_path=path, out_root=out)
    assert "ghost: source module 'NoSuchModule' not found" in str(info.value)
    assert not out.exists()  # the good families were not written either


def test_size_cap_names_the_family_and_refuses(tmp_path: Path, coverage: Path, monkeypatch):
    monkeypatch.setattr(families, "MAX_GENERATED_JSON_BYTES", 200)
    path = _write_table(tmp_path / "families.json", _table([_family("acme-trucks", ["AcmeOne"], ["Acme"])],
                                                           coverage, max_bytes=200))
    out = tmp_path / "out"
    with pytest.raises(FamilyError, match=r"acme-trucks: .*over the 200-byte cap"):
        families.generate_families(families_path=path, out_root=out)
    assert not out.exists()


# ---------------------------------------------------------------------------
# SHA-256 dedupe
# ---------------------------------------------------------------------------

def test_identical_documents_are_imported_once_with_both_labels(tmp_path: Path, three_family_table: Path):
    out = tmp_path / "out"
    families.generate_families(families_path=three_family_table, only=["acme-trucks"], out_root=out)
    acme = out / "acme-trucks"
    dtcs = _load(acme / "dtcs.json")
    assert len(dtcs) == 2  # one set of records, not two
    assert len(_load(acme / "ecus.json")) == 1
    assert "AcmeOne" in dtcs[0]["source"] and "AcmeTwo" in dtcs[0]["source"]  # both labels kept as provenance
    report = _load(acme / "import_report.json")
    assert report["counts"]["distinct_documents"] == 1
    assert report["counts"]["deduplicated_inputs"] == 1
    assert report["documents"][0]["labels"] == ["AcmeOne", "AcmeTwo"]
    assert len(report["documents"][0]["sha256"]) == 64
    assert "AcmeOne, AcmeTwo" in (acme / "COVERAGE.md").read_text(encoding="utf-8")


# ---------------------------------------------------------------------------
# Determinism
# ---------------------------------------------------------------------------

def test_two_runs_are_byte_identical_including_the_gseoem(tmp_path: Path, three_family_table: Path):
    families.generate_families(families_path=three_family_table, out_root=tmp_path / "run_a")
    families.generate_families(families_path=three_family_table, out_root=tmp_path / "run_b")
    a = _tree_bytes(tmp_path / "run_a")
    b = _tree_bytes(tmp_path / "run_b")
    assert a.keys() == b.keys()
    assert any(name.endswith(".gseoem") for name in a)
    assert all(a[name] == b[name] for name in a)


# ---------------------------------------------------------------------------
# Allison-style additive base (base 0.1.0 + WTEC document)
# ---------------------------------------------------------------------------

def _allison_base(tmp_path: Path) -> Path:
    base = tmp_path / "base-allison"
    base.mkdir()
    manifest = {
        "format_version": 1, "id": "allison", "name": "Allison base", "version": "0.1.0",
        "engine_api_min": "1.0.0", "engine_api_max": "1.9.0", "tier": 0,
        "match": {"makes": ["Allison"], "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": ["j1939"], "ecu_ids": []},
        "priority": 10, "capabilities": ["read_dtc"], "files": [], "source": "base source text",
        "coverage_note": "base note",
    }

    def dtc(code, numeric=None, desc=None):
        return {"display_code": code, "numeric_code": numeric, "description": desc, "system": None,
                "severity": None, "spn": None, "fmi": None, "protocol": None, "source": f"base {code}"}

    dtcs = [dtc("P0100", desc="Base text 100"), dtc("P0200"), dtc("P0300", numeric="5"),
            dtc("P0500", desc="Base text 500")]
    pids = [{"id": "dp_0001", "name": "Ignition Voltage", "description": None, "unit": None,
             "scaling_kind": "linear", "scale": None, "offset": None, "enum_values": [], "bits": [],
             "source": "base pid"}]
    ecus = [{"id": "TCM", "name": "Transmission control module", "description": "base", "request_id": None,
             "response_id": None, "target_address": None, "source_address": None, "protocols": ["j1939"],
             "source": "base ecu"}]
    (base / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    (base / "ecus.json").write_text(json.dumps(ecus, indent=2), encoding="utf-8")
    (base / "dtcs.json").write_text(json.dumps(dtcs, indent=2), encoding="utf-8")
    (base / "pids.json").write_text(json.dumps(pids, indent=2), encoding="utf-8")
    (base / "services.json").write_text("[]", encoding="utf-8")
    (base / "vehicles.json").write_text("[]", encoding="utf-8")
    return base


WTEC_DOC = module_xml("AllisonWTEC", "AllisonWTEC", dtcs=[
    ("P0100", 11),                      # base null numeric, base description kept
    ("P0200", 22, "WTEC wording 200"),  # base description null: filled from WTEC TEXT
    ("P0300", 7),                       # base numeric 5: conflict, left null
    ("P0400", 40),                      # new code
    ("P0500", 50, "Other wording 500"), # base description kept, difference reported
], dops=[("DP_0001", 8), ("DP_0002", 8)])


@pytest.fixture
def wtec_coverage(tmp_path: Path) -> Path:
    root = tmp_path / "wtec-coverage"
    root.mkdir()
    make_pdx(root / "WTECII.pdx", {"AllisonWTEC.odx-d": WTEC_DOC})
    _folder(root / "WTECIII_extracted", {"AllisonWTEC.odx-d": WTEC_DOC})  # byte-identical second copy
    return root


def _allison_table(tmp_path: Path, base: Path, *, unique_dtcs: int = 5) -> Path:
    fam = {
        "id": "allison", "name": "Allison 0.2.0", "version": "0.2.0", "priority": 10, "tier": 0,
        "output_dir": "data/oem-packages/allison-0.2.0", "import_make": "Allison",
        "base_package": {"id": "allison", "version": "0.1.0", "path": str(base), "required": True,
                         "rule": "synthetic base"},
        "match": {"makes": ["Allison"], "year_min": None, "year_max": None, "regions": ["heavy_duty"],
                  "protocols": ["j1939"]},
        "sources": ["WTECII", "WTECIII"],
        "source_documents": [{"import_module": "WTECII", "provenance_modules": ["WTECII", "WTECIII"],
                              "document": "AllisonWTEC.odx-d", "identical_sha256": True,
                              "unique_dtcs": unique_dtcs}],
        "component_make": True, "applicability": "unverified",
        "vehicle_entries": [_vehicle("Allison", "WTEC II")],
        "coverage_note": "synthetic allison 0.2.0 note",
        "basis": "synthetic",
    }
    return _write_table(tmp_path / "allison" / "families.json", _table([fam], tmp_path / "unused"))


def test_allison_base_rows_survive_and_collisions_are_reported(tmp_path: Path, wtec_coverage: Path):
    base = _allison_base(tmp_path)
    table = _allison_table(tmp_path, base)
    out = tmp_path / "out"
    results = families.generate_families(families_path=table, coverage_root=wtec_coverage, out_root=out)
    assert results[0]["validate_ok"] and results[0]["id"] == "allison"
    tree = out / "allison-0.2.0"

    dtcs = {d["display_code"]: d for d in _load(tree / "dtcs.json")}
    assert set(dtcs) == {"P0100", "P0200", "P0300", "P0400", "P0500"}
    assert dtcs["P0100"]["description"] == "Base text 100"  # base description never erased
    assert dtcs["P0500"]["description"] == "Base text 500"  # base wins over a different WTEC wording
    assert dtcs["P0200"]["description"] == "WTEC wording 200"  # null base filled, not erased
    assert dtcs["P0100"]["numeric_code"] is None  # WTEC numeric not applied to a base row without one
    assert dtcs["P0200"]["numeric_code"] is None
    assert dtcs["P0300"]["numeric_code"] is None  # conflicting numeric becomes null
    assert dtcs["P0400"]["numeric_code"] == "40"  # new WTEC-only code keeps its numeric code
    assert "WTECII" in dtcs["P0100"]["source"] and "WTECIII" in dtcs["P0100"]["source"]  # provenance appended

    report = _load(tree / "import_report.json")
    conflicts = "\n".join(report["conflicts_left_null"])
    assert "DTC P0300: base numeric 5 differs from WTECII, WTECIII numeric 7" in conflicts
    assert "DTC P0100: family-specific numeric trouble code 11" in conflicts
    assert any("P0500" in note and "differs" in note for note in report["base_collisions"])

    ecu_ids = [e["id"] for e in _load(tree / "ecus.json")]
    assert sorted(ecu_ids) == ["AllisonWTEC", "TCM"]

    pids = {p["id"]: p for p in _load(tree / "pids.json")}
    assert pids["dp_0001"]["name"] == "Ignition Voltage"  # base PID untouched
    assert pids["dp_0002"]["name"] == "DP_0002"
    scoped = [p for p in pids.values() if p["name"] == "DP_0001"]
    assert len(scoped) == 1 and scoped[0]["id"].startswith("dp_0001_")  # same id, different name: source-scoped id
    assert any("PID dp_0001" in c for c in report["conflicts_left_null"])

    assert report["counts"]["base_dtcs"] == 4
    assert validate_path(tree / "allison-0.2.0.gseoem").ok


def test_allison_declared_unique_dtc_count_is_verified(tmp_path: Path, wtec_coverage: Path):
    base = _allison_base(tmp_path)
    table = _allison_table(tmp_path, base, unique_dtcs=6)
    with pytest.raises(FamilyError, match="has 5 unique DTC codes; the table declares 6"):
        families.generate_families(families_path=table, coverage_root=wtec_coverage, out_root=tmp_path / "out")


def test_allison_base_must_be_the_declared_version(tmp_path: Path, wtec_coverage: Path):
    base = _allison_base(tmp_path)
    manifest = json.loads((base / "manifest.json").read_text(encoding="utf-8"))
    manifest["version"] = "0.0.9"
    (base / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    table = _allison_table(tmp_path, base)
    with pytest.raises(FamilyError, match="base package is allison 0.0.9; the table expects allison 0.1.0"):
        families.generate_families(families_path=table, coverage_root=wtec_coverage, out_root=tmp_path / "out")


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def test_cli_generate_families_json_and_exit_codes(tmp_path: Path, three_family_table: Path, capsys):
    out = tmp_path / "out"
    rc = cli.main(["generate-families", "--families", str(three_family_table), "--out-root", str(out),
                   "--only", "zero-abs,widget-engine", "--json"])
    assert rc == 0
    printed = json.loads(capsys.readouterr().out)
    assert [r["id"] for r in printed] == ["widget-engine", "zero-abs"]
    assert all(r["validate_ok"] for r in printed)

    rc = cli.main(["generate-families", "--families", str(three_family_table), "--out-root", str(out),
                   "--only", "missing-id"])
    assert rc == 1
    assert "unknown family id" in capsys.readouterr().err


# ---------------------------------------------------------------------------
# Real Reference data (skips when Reference/ is absent)
# ---------------------------------------------------------------------------

def test_real_paccar_family_matches_the_measured_counts(tmp_path: Path):
    coverage = reference.DEFAULT_REFERENCE_DIR / "output" / "coverage"
    if not (coverage / "paccar.pdx").is_file():
        pytest.skip("Reference/ is not present on this machine")
    results = families.generate_families(only=["paccar"], out_root=tmp_path / "out")
    assert results[0]["validate_ok"]
    tree = tmp_path / "out" / "paccar"
    report = _load(tree / "import_report.json")
    per_source = {s["label"]: (s["dtc_rows"], s["pid_rows"]) for s in report["sources"]}
    # paccar.pdx alone measures 1466 DTCs and 805 data objects (task 1). The family also imports PaccarBodyChassis
    # (422 data objects, no DTCs) and EatonPaccar_Transmission (4 rows, 3 distinct names).
    assert per_source["paccar"] == (1466, 805)
    assert per_source["PaccarBodyChassis"] == (0, 422)
    assert per_source["EatonPaccar_Transmission"] == (0, 4)
    assert len(_load(tree / "dtcs.json")) == 1466
    assert len(_load(tree / "pids.json")) == 1230  # 805 + 422 + 3 distinct names, no id overlaps
    assert validate_path(tree / f"paccar-{results[0]['version']}.gseoem").ok
