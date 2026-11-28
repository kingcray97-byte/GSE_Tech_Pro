"""Command-line entry point: ``python -m oem_packager <command>`` (run from ``tools/oem-packager``)."""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

from . import model, reference, source
from .package import PackageError, build_package, validate_path

SEMVER_TEXT = re.compile(r"^[0-9]+\.[0-9]+\.[0-9]+$")


def _semver(text: str) -> str:
    if not SEMVER_TEXT.match(text):
        raise argparse.ArgumentTypeError(f"'{text}' is not SemVer major.minor.patch")
    return text


def _add_reference_args(p: argparse.ArgumentParser) -> None:
    p.add_argument("--reference-dir", type=Path, default=None,
                   help="Reference/Heavy duty OEM folder (default: repo copy, read-only)")
    p.add_argument("--parser-dir", type=Path, default=None,
                   help="folder with parser.py and en_parser.py (default: <reference-dir>/bin_parser)")


def _add_identity_args(p: argparse.ArgumentParser, required: bool) -> None:
    p.add_argument("--id", required=required, help="package id, e.g. allison or allison.gen3")
    p.add_argument("--name", required=required, help="display name")
    p.add_argument("--version", required=required, type=_semver, help="package SemVer, e.g. 0.1.0")
    p.add_argument("--make", default="Allison", help="make matched by the package (default: Allison)")
    p.add_argument("--region", default="heavy_duty", choices=model.REGIONS)
    p.add_argument("--priority", type=int, default=10)


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(prog="oem_packager", description="Developer-side OEM package tool (ADR-015)")
    sub = ap.add_subparsers(dest="command", required=True)

    imp = sub.add_parser("import-nexiq", help="import one NEXIQ .BIN (+ .EN) into a single-family source tree")
    imp.add_argument("--bin", type=Path, default=None, help="NEXIQ .BIN file")
    imp.add_argument("--en", type=Path, default=None, help="NEXIQ .EN companion file")
    _add_identity_args(imp, required=True)
    imp.add_argument("--model", default=None,
                     help="transmission family name for the component-level vehicle entry (default: --name)")
    imp.add_argument("--out", type=Path, required=True, help="output source-tree folder")
    _add_reference_args(imp)

    mrg = sub.add_parser("merge", help="merge family source trees into one package source tree")
    mrg.add_argument("--src", type=Path, action="append", required=True, help="family source tree (repeatable)")
    _add_identity_args(mrg, required=True)
    mrg.add_argument("--source", default="NEXIQ eTechnician VehicleData (developer-side import); no vendor binaries bundled",
                     help="manifest source citation")
    mrg.add_argument("--out", type=Path, required=True, help="output source-tree folder")

    bld = sub.add_parser("build", help="build a deterministic .gseoem from a source tree")
    bld.add_argument("--src", type=Path, required=True)
    bld.add_argument("--out", type=Path, required=True, help="output .gseoem file")

    val = sub.add_parser("validate", help="validate a .gseoem file or an unpacked folder")
    val.add_argument("path", type=Path)
    val.add_argument("--json", action="store_true", help="print the report as JSON")
    return ap


def _print_report(report, as_json: bool) -> None:
    if as_json:
        print(json.dumps({"path": report.path, "ok": report.ok, "errors": report.errors,
                          "warnings": report.warnings, "counts": report.counts}, indent=2))
        return
    status = "OK" if report.ok else "FAILED"
    print(f"{status}: {report.path}")
    for err in report.errors:
        print(f"  error: {err}")
    for warn in report.warnings:
        print(f"  warning: {warn}")
    if report.counts:
        print("  counts: " + ", ".join(f"{k}={v}" for k, v in report.counts.items()))


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        if args.command == "import-nexiq":
            if args.bin is None and args.en is None:
                print("import-nexiq needs --bin and/or --en", file=sys.stderr)
                return 2
            parsers = reference.load_nexiq_parsers(args.parser_dir, args.reference_dir)
            report = source.import_nexiq(
                bin_path=args.bin, en_path=args.en, out_dir=args.out, package_id=args.id, name=args.name,
                version=args.version, make=args.make, region=args.region, priority=args.priority, parsers=parsers,
                model_name=args.model,
            )
            s = report["stats"]
            print(f"imported {args.id} -> {args.out}")
            print(f"  tier {report['tier']}; DTCs {s['dtc_total']} ({s['dtc_described']} described); "
                  f"PIDs {s['pid_total']} ({s['pid_units']} units)")
            print(f"  confidence {s['dtc_confidence']}")
            return 0

        if args.command == "merge":
            report = source.merge_trees(
                args.src, args.out, package_id=args.id, name=args.name, version=args.version,
                make=args.make, region=args.region, priority=args.priority, source_text=args.source,
            )
            s = report["stats"]
            print(f"merged {args.id} -> {args.out}")
            print(f"  tier {report['tier']}; DTCs {s['dtc_total']} ({s['dtc_described']} described); "
                  f"PIDs {s['pid_total']} ({s['pid_units']} units); conflicts left null: {len(report['conflicts_left_null'])}")
            return 0

        if args.command == "build":
            result = build_package(args.src, args.out)
            print(f"built {result['out']} ({result['bytes']} bytes, {result['entries']} entries)")
            print(f"  sha256 {result['sha256']}")
            for warn in result["warnings"]:
                print(f"  warning: {warn}")
            report = validate_path(args.out)
            _print_report(report, as_json=False)
            return 0 if report.ok else 1

        if args.command == "validate":
            report = validate_path(args.path)
            _print_report(report, as_json=args.json)
            return 0 if report.ok else 1
    except PackageError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 1
    except reference.ReferenceMissing as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    return 2