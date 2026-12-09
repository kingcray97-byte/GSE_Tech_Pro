#!/usr/bin/env python3
"""Regenerate the Allison package from the NEXIQ reference data (developer-side, never shipped).

Steps: import each family (BIN + EN) into a staging folder, merge the families into
``tools/oem-packager/base/allison-0.1.0`` (source tree + COVERAGE.md), build ``allison-0.1.0.gseoem``, then validate it.
That tree is the packager's Allison base (families.json ``base_package``); it is never shipped. The shipped
Allison package is ``data/oem-packages/allison`` (0.6.0 and later), which this script never touches.
Run from anywhere: ``python tools/oem-packager/scripts/make_allison.py``.
"""

from __future__ import annotations

import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

TOOL_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT = TOOL_DIR.parents[1]
REFERENCE_DIR = REPO_ROOT / "Reference" / "Heavy duty OEM"
VEHICLE_DATA = REFERENCE_DIR / "NEXIQ" / "eTechnician" / "VehicleData"
OUT_DIR = TOOL_DIR / "base" / "allison-0.1.0"
PACKAGE_VERSION = "0.1.0"

# (package id, display name, BIN, EN, transmission family name used for the component-level vehicle entry).
# The family names are taken from the NEXIQ file names and EN "Gen 4 1K/2K" / "Gen 4 3K/4K" labels.
FAMILIES = [
    ("allison.gen3", "Allison Gen 3", "Allison_Gen_3.BIN", "Allison_Gen_3.EN", "Gen 3"),
    ("allison.gen4_1k2k", "Allison Gen 4 1K/2K", "Allison_Gen_4_1K2K.BIN", "Allison_Gen_4.EN", "Gen 4 1K/2K"),
    ("allison.gen4_3k4k", "Allison Gen 4 3K/4K", "Allison_Gen_4_3K4K.BIN", "Allison_Gen_4.EN", "Gen 4 3K/4K"),
]
SOURCE_TEXT = (
    "NEXIQ eTechnician VehicleData (developer-side import): Allison_Gen_3.BIN + .EN; "
    "Allison_Gen_4_1K2K.BIN, Allison_Gen_4_3K4K.BIN, Allison_Gen_4.EN (shared DTC table). "
    "No vendor binaries are bundled; only derived JSON is stored."
)


def run(args: list[str]) -> None:
    print("+ python -m oem_packager " + " ".join(args))
    subprocess.run([sys.executable, "-m", "oem_packager", *args], cwd=TOOL_DIR, check=True)


def main() -> int:
    if not VEHICLE_DATA.is_dir():
        print(f"Reference data not found at {VEHICLE_DATA}; nothing to do.", file=sys.stderr)
        return 2
    stage = Path(tempfile.mkdtemp(prefix="oem-allison-"))
    try:
        family_dirs = []
        for pkg_id, name, bin_name, en_name, family in FAMILIES:
            out = stage / pkg_id
            run(["import-nexiq",
                 "--bin", str(VEHICLE_DATA / bin_name),
                 "--en", str(VEHICLE_DATA / en_name),
                 "--id", pkg_id, "--name", name, "--model", family, "--version", PACKAGE_VERSION,
                 "--out", str(out), "--reference-dir", str(REFERENCE_DIR)])
            family_dirs.append(out)

        args = ["merge"]
        for d in family_dirs:
            args += ["--src", str(d)]
        args += ["--id", "allison", "--name", "Allison Transmission (Gen 3, Gen 4)",
                 "--version", PACKAGE_VERSION, "--source", SOURCE_TEXT, "--out", str(OUT_DIR)]
        run(args)

        package = OUT_DIR / f"allison-{PACKAGE_VERSION}.gseoem"
        run(["build", "--src", str(OUT_DIR), "--out", str(package)])  # build validates the result
        return 0
    finally:
        shutil.rmtree(stage, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())