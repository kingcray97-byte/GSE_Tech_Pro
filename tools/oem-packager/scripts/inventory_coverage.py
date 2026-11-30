#!/usr/bin/env python3
"""Inventory the vendor ODX coverage folder: one row per ODX module (read-only, developer-side).

Walks Reference/Heavy duty OEM/output/coverage and prints, per module, the family folder, the module name, the DTC
and PID (data object) counts, and the file size. Nothing is copied and nothing under Reference/ is written. Use
--out to save the same rows as CSV. Reference paths and content are never committed.

Run from anywhere: python tools/oem-packager/scripts/inventory_coverage.py [--coverage-dir DIR] [--out FILE.csv]
"""

from __future__ import annotations

import argparse
import csv
import sys
from pathlib import Path

TOOL_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT = TOOL_DIR.parents[1]
DEFAULT_COVERAGE = REPO_ROOT / "Reference" / "Heavy duty OEM" / "output" / "coverage"
sys.path.insert(0, str(TOOL_DIR))

from oem_packager import odx  # noqa: E402  (after the sys.path setup)
from oem_packager.package import PackageError  # noqa: E402

COLUMNS = ["folder", "family", "module_file", "module", "dtc", "pid", "file_bytes", "anonymous_family"]


def _rows_for(path: Path, src: odx.OdxSource) -> list[dict]:
    rows = []
    family = odx.family_id(src.label)
    anonymous = odx.is_anonymous_family(src.label)
    for part in src.parts:
        size = (path / part.file).stat().st_size if src.kind == "folder" else path.stat().st_size
        for mod in part.modules:
            rows.append({
                "folder": src.label,
                "family": family,
                "module_file": part.file,
                "module": mod.name,
                "dtc": len(mod.dtcs),
                "pid": len(mod.dops),
                "file_bytes": size,
                "anonymous_family": "yes" if anonymous else "no",
            })
    return rows


def collect(coverage: Path) -> tuple[list[dict], list[str]]:
    """Rows for every *_extracted folder, plus .pdx files that have no extracted folder."""
    rows: list[dict] = []
    errors: list[str] = []
    for folder in sorted(p for p in coverage.iterdir() if p.is_dir() and p.name.lower().endswith("_extracted")):
        try:
            rows += _rows_for(folder, odx.read_source(folder))
        except PackageError as exc:
            errors.append(str(exc))
    for pdx in sorted(coverage.glob("*.pdx")):
        if (coverage / (pdx.stem + "_extracted")).is_dir():
            continue  # already read from its extracted folder
        try:
            rows += _rows_for(pdx, odx.read_source(pdx))
        except PackageError as exc:
            errors.append(str(exc))
    return rows, errors


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Inventory the ODX coverage folder (read-only).")
    ap.add_argument("--coverage-dir", type=Path, default=DEFAULT_COVERAGE)
    ap.add_argument("--out", type=Path, default=None, help="also write the rows to this CSV file")
    args = ap.parse_args(argv)

    coverage = args.coverage_dir
    if not coverage.is_dir():
        print(f"coverage folder not found: {coverage}", file=sys.stderr)
        return 2

    rows, errors = collect(coverage)
    widths = {c: max([len(c)] + [len(str(r[c])) for r in rows]) for c in COLUMNS}
    print("  ".join(c.ljust(widths[c]) for c in COLUMNS))
    for r in rows:
        print("  ".join(("" if r[c] is None else str(r[c])).ljust(widths[c]) for c in COLUMNS))

    families = {r["family"] for r in rows}
    print()
    print(f"modules {len(rows)} in {len(families)} families; DTC rows {sum(r['dtc'] for r in rows)}; "
          f"PID rows {sum(r['pid'] for r in rows)}; errors {len(errors)}")
    for err in errors:
        print(f"  error: {err}", file=sys.stderr)

    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        with args.out.open("w", newline="", encoding="utf-8") as fh:
            writer = csv.DictWriter(fh, fieldnames=COLUMNS)
            writer.writeheader()
            writer.writerows(rows)
        print(f"wrote {args.out}")
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
