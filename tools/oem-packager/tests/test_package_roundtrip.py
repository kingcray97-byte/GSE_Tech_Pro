"""build -> validate round trip, hash mismatch, determinism, and the refusals that the tablet loader repeats."""

from __future__ import annotations

import json
import shutil
import stat
import zipfile
from pathlib import Path

import pytest

from oem_packager import model
from oem_packager.package import PackageError, build_package, validate_path

from .helpers import dtc, valid_tree, write_json


def _build(tree: Path, out: Path) -> Path:
    build_package(tree, out)
    return out


def _rewrite_zip(src: Path, dst: Path, replace: dict[str, bytes] | None = None, extra: dict[str, bytes] | None = None,
                 drop: set[str] | None = None, symlink: str | None = None):
    """Copy every entry of ``src`` into ``dst`` with optional replacements/extra/drops (for negative tests)."""
    replace = replace or {}
    drop = drop or set()
    with zipfile.ZipFile(src) as zin, zipfile.ZipFile(dst, "w", compression=zipfile.ZIP_DEFLATED) as zout:
        for info in zin.infolist():
            if info.filename in drop:
                continue
            data = replace.get(info.filename, zin.read(info.filename))
            zout.writestr(info.filename, data)
        for name, data in (extra or {}).items():
            zout.writestr(name, data)
        if symlink:
            info = zipfile.ZipInfo(symlink)
            info.external_attr = (stat.S_IFLNK | 0o777) << 16
            zout.writestr(info, b"dtcs.json")
    return dst


def test_build_then_validate_round_trip(tmp_path: Path):
    tree = valid_tree(tmp_path / "src")
    pkg = _build(tree, tmp_path / "out.gseoem")
    report = validate_path(pkg)
    assert report.ok, report.errors
    assert report.counts["dtcs"] == 1 and report.counts["ecus"] == 1
    listed = {f["path"]: f for f in report.manifest["files"]}
    assert sorted(listed) == ["dtcs.json", "ecus.json", "pids.json", "services.json", "vehicles.json"]
    for name, entry in listed.items():
        data = zipfile.ZipFile(pkg).read(name)
        assert entry["size_bytes"] == len(data)


def test_hash_mismatch_is_rejected(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    tampered_dtcs = json.dumps([dtc("P0123", "Tampered without updating the manifest")], indent=2).encode()
    bad = _rewrite_zip(pkg, tmp_path / "bad.gseoem", replace={"dtcs.json": tampered_dtcs})
    report = validate_path(bad)
    assert not report.ok
    assert any("SHA-256 mismatch for 'dtcs.json'" in e for e in report.errors)


def test_unlisted_and_missing_files_are_rejected(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    extra = _rewrite_zip(pkg, tmp_path / "extra.gseoem", extra={"pids.json.bak": b"[]"})
    assert any("not a known package file" in e or "not listed" in e for e in validate_path(extra).errors)
    missing = _rewrite_zip(pkg, tmp_path / "missing.gseoem", drop={"vehicles.json"})
    assert any("missing from the package" in e for e in validate_path(missing).errors)


@pytest.mark.parametrize("name", ["../evil.json", "/abs/evil.json", "C:/evil.json", "procedures/../../evil.json",
                                  "dir\\evil.json", "sub/../dtcs.json", "payload.py", "procedures/a/b.json"])
def test_zip_slip_and_unknown_names_are_rejected(tmp_path: Path, name):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    bad = _rewrite_zip(pkg, tmp_path / "bad.gseoem", extra={name: b"{}"})
    report = validate_path(bad)
    assert not report.ok
    assert any("unsafe" in e or "not a known package file" in e for e in report.errors), report.errors


def test_symlink_entry_is_rejected(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    bad = _rewrite_zip(pkg, tmp_path / "bad.gseoem", symlink="strings/link.json")
    report = validate_path(bad)
    assert any("symlink" in e for e in report.errors)


def test_duplicate_zip_entries_are_rejected(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    bad = _rewrite_zip(pkg, tmp_path / "bad.gseoem", extra={"dtcs.json": b"[]"})
    assert any("duplicate entry 'dtcs.json'" in e for e in validate_path(bad).errors)


def test_wrong_case_package_file_name_is_refused(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    bad = _rewrite_zip(pkg, tmp_path / "bad.gseoem", extra={"DTCS.json": b"[]"})
    assert any("not a known package file" in e for e in validate_path(bad).errors)


def test_build_refuses_stray_files_and_duplicate_dtc_codes(tmp_path: Path):
    tree = valid_tree(tmp_path / "src")
    (tree / "notes.txt").write_text("stray", encoding="utf-8")  # strings/ is the only allowed text folder
    with pytest.raises(PackageError, match="not a known package file"):
        build_package(tree, tmp_path / "x.gseoem")
    (tree / "notes.txt").unlink()
    write_json(tree / "dtcs.json", [dtc("P0122"), dtc("P0122")])
    with pytest.raises(PackageError, match="duplicate DTC display code 'P0122'"):
        build_package(tree, tmp_path / "x.gseoem")


def test_build_never_writes_partial_output_on_error(tmp_path: Path):
    tree = valid_tree(tmp_path / "src", tier=3)  # tier 3 claims procedures that do not exist
    out = tmp_path / "x.gseoem"
    with pytest.raises(PackageError):
        build_package(tree, out)
    assert not out.exists()


def test_build_is_byte_identical_for_the_same_input(tmp_path: Path):
    tree = valid_tree(tmp_path / "src")
    a = _build(tree, tmp_path / "a.gseoem")
    b = _build(tree, tmp_path / "b.gseoem")
    copy = tmp_path / "copy"
    shutil.copytree(tree, copy)
    c = _build(copy, tmp_path / "c.gseoem")
    assert a.read_bytes() == b.read_bytes() == c.read_bytes()


def test_zip_entries_have_fixed_timestamps_and_sorted_names(tmp_path: Path):
    pkg = _build(valid_tree(tmp_path / "src"), tmp_path / "ok.gseoem")
    infos = zipfile.ZipFile(pkg).infolist()
    assert all(i.date_time == (1980, 1, 1, 0, 0, 0) for i in infos)
    names = [i.filename for i in infos]
    assert names[0] == model.MANIFEST_NAME
    assert names[1:] == sorted(names[1:])


def test_source_tree_validation_warns_about_missing_hashes(tmp_path: Path):
    report = validate_path(valid_tree(tmp_path / "src"))
    assert report.ok
    assert any("source tree" in w for w in report.warnings)