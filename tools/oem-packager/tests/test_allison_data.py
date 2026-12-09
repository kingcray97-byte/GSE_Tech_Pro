"""Real-data checks. The reference test is skipped when Reference/ is absent (rule: the tool never ships it)."""

from __future__ import annotations

from pathlib import Path

import pytest

from oem_packager import reference, source
from oem_packager.package import validate_path

VEHICLE_DATA = reference.default_vehicle_data_dir()
HAVE_REFERENCE = (VEHICLE_DATA / "Allison_Gen_3.BIN").is_file()
REPO_PACKAGE = reference.REPO_ROOT / "tools" / "oem-packager" / "base" / "allison-0.1.0" / "allison-0.1.0.gseoem"


@pytest.mark.skipif(not HAVE_REFERENCE, reason="Reference/Heavy duty OEM NEXIQ data not present")
def test_real_allison_gen3_import_has_dtcs_and_pids(tmp_path: Path):
    parsers = reference.load_nexiq_parsers()
    report = source.import_nexiq(
        bin_path=VEHICLE_DATA / "Allison_Gen_3.BIN", en_path=VEHICLE_DATA / "Allison_Gen_3.EN",
        out_dir=tmp_path / "gen3", package_id="allison.gen3", name="Allison Gen 3", version="0.1.0",
        make="Allison", region="heavy_duty", priority=10, parsers=parsers,
    )
    assert report["stats"]["dtc_total"] > 0
    assert report["stats"]["pid_total"] > 0
    assert report["tier"] == 0  # PID names exist but units do not
    assert validate_path(tmp_path / "gen3").ok


@pytest.mark.skipif(not REPO_PACKAGE.is_file(), reason="allison-0.1.0.gseoem not built yet")
def test_committed_allison_package_validates_with_expected_counts():
    report = validate_path(REPO_PACKAGE)
    assert report.ok, report.errors
    assert report.counts["dtcs"] > 0 and report.counts["pids"] > 0
    assert report.manifest["id"] == "allison"
    assert report.manifest["tier"] == 0
    assert report.manifest["version"] == "0.1.0"