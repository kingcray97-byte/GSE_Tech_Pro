"""Command-line entry point: ``python -m oem_packager <command>`` (run from ``tools/oem-packager``)."""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

from . import automotive, families, model, opendbc, pdx_import, reference, savvycan, source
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

    pdx = sub.add_parser("import-pdx", help="import ODX/PDX modules (.pdx files or extracted folders) into one source tree")
    pdx.add_argument("--pdx", type=Path, action="append", required=True,
                     help="a .pdx file or an extracted folder holding index.xml (repeatable)")
    pdx.add_argument("--id", required=True, help="package id, e.g. paccar")
    pdx.add_argument("--name", required=True, help="display name")
    pdx.add_argument("--version", required=True, type=_semver, help="package SemVer, e.g. 0.1.0")
    pdx.add_argument("--make", required=True,
                     help="make matched by the package (required: the ODX data does not say which vehicles it fits)")
    pdx.add_argument("--model", default=None, help="component-level vehicle model name (default: --name)")
    pdx.add_argument("--region", default="heavy_duty", choices=model.REGIONS)
    pdx.add_argument("--priority", type=int, default=10)
    pdx.add_argument("--protocol", action="append", default=[], choices=model.PROTOCOLS,
                     help="protocol for the ECUs and match rules (repeatable; not read from the ODX)")
    pdx.add_argument("--out", type=Path, required=True, help="output source-tree folder")

    mrg = sub.add_parser("merge", help="merge family source trees into one package source tree")
    mrg.add_argument("--src", type=Path, action="append", required=True, help="family source tree (repeatable)")
    _add_identity_args(mrg, required=True)
    mrg.add_argument("--source", default="NEXIQ eTechnician VehicleData (developer-side import); no vendor binaries bundled",
                     help="manifest source citation")
    mrg.add_argument("--out", type=Path, required=True, help="output source-tree folder")

    bld = sub.add_parser("build", help="build a deterministic .gseoem from a source tree")
    bld.add_argument("--src", type=Path, required=True)
    bld.add_argument("--out", type=Path, required=True, help="output .gseoem file")

    gen = sub.add_parser("generate-families",
                         help="generate, build and validate one package per family in families.json")
    gen.add_argument("--families", type=Path, default=Path(families.DEFAULT_TABLE),
                     help="decision table (default: data/oem-packages/families.json)")
    gen.add_argument("--coverage-root", type=Path, default=None,
                     help="read-only vendor coverage folder (default: source_root in the table)")
    gen.add_argument("--only", action="append", default=None,
                     help="family id(s), comma-separated and repeatable (default: every family)")
    gen.add_argument("--out-root", type=Path, default=Path(families.DEFAULT_OUT_ROOT),
                     help="folder that receives each family's output_dir name (default: data/oem-packages)")
    gen.add_argument("--json", action="store_true", help="print the per-family results as JSON")

    nrm = sub.add_parser("normalize",
                         help="make a source tree from another tool (e.g. an automotive extraction) loader-valid")
    nrm.add_argument("--src", type=Path, required=True, help="input source tree (read only)")
    nrm.add_argument("--out", type=Path, required=True, help="output source-tree folder (replaced)")
    nrm.add_argument("--region", action="append", default=None, choices=model.REGIONS,
                     help="match region(s), replacing the input's (repeatable; one value also sets every vehicle entry)")
    nrm.add_argument("--protocol-map", action="append", default=[], metavar="TOKEN=PROTOCOL",
                     help="map an OEM transport token to a ProtocolType (repeatable), on top of the built-in aliases")
    nrm.add_argument("--id", default=None, help="new package id (default: keep)")
    nrm.add_argument("--version", default=None, type=_semver, help="new package SemVer (default: keep)")
    nrm.add_argument("--no-transport-topology", action="store_true",
                     help="do not record source transport tokens as topology.json networks")
    nrm.add_argument("--make", action="append", default=None,
                     help="vehicle make(s) to match, replacing the input's (repeatable; the app compares makes exactly)")
    nrm.add_argument("--priority", type=int, default=None, help="new manifest priority (default: keep)")

    cmb = sub.add_parser("combine", help="combine loader-valid source trees of one make into one tree")
    cmb.add_argument("--src", type=Path, action="append", required=True, help="source tree (repeatable, 2 or more)")
    cmb.add_argument("--out", type=Path, required=True, help="output source-tree folder (replaced)")
    cmb.add_argument("--id", required=True, help="package id")
    cmb.add_argument("--name", required=True, help="display name")
    cmb.add_argument("--version", required=True, type=_semver, help="package SemVer")
    cmb.add_argument("--make", action="append", default=None,
                     help="make(s) to match (repeatable; default: the union of the inputs' makes)")
    cmb.add_argument("--priority", type=int, default=None, help="priority (default: the highest input priority)")
    cmb.add_argument("--note-conflicts", action="store_true",
                     help="keep the first --src's DTC wording and append differing wordings as a note "
                          "(default: leave the description null)")

    ext = sub.add_parser("import-extended",
                         help="add topology / coding / bi-directional control / reset rows from CSV staging files")
    ext.add_argument("--staging", type=Path, required=True, help="folder laid out like templates/extended/")
    ext.add_argument("--into", type=Path, required=True, help="source tree to update")
    ext.add_argument("--add-missing-ecus", action="store_true",
                     help="add an ECU (addressing null) for every ecu_id the rows reference but ecus.json lacks")

    top = sub.add_parser("import-topology", help="add topology.json networks from a known extraction CSV")
    top.add_argument("--format", required=True, choices=automotive.TOPOLOGY_FORMATS)
    top.add_argument("--csv", type=Path, required=True, help="input CSV (read only)")
    top.add_argument("--into", type=Path, required=True, help="source tree to update")
    top.add_argument("--platform", action="append", default=None,
                     help="only rows for this platform / topology name (repeatable)")
    top.add_argument("--confidence", default=None, choices=model.CONFIDENCE_VALUES,
                     help="override the format's default confidence")
    top.add_argument("--add-missing-ecus", action="store_true",
                     help="add an ECU (addressing null; the bus addressing is in topology.json) for every new node")

    odb = sub.add_parser("import-opendbc",
                         help="build one source tree per opendbc brand (ECU CAN addressing, topology, vehicle years)")
    odb.add_argument("--opendbc", type=Path, required=True, help="opendbc checkout (read only, never imported)")
    odb.add_argument("--out", type=Path, required=True, help="folder that receives opendbc-<brand>/ trees")
    odb.add_argument("--brand", action="append", default=None, help="only this opendbc brand folder (repeatable)")
    odb.add_argument("--version", type=_semver, default=None, help="package version (default: opendbc's version)")
    odb.add_argument("--priority", type=int, default=opendbc.DEFAULT_PRIORITY,
                     help=f"package priority (default {opendbc.DEFAULT_PRIORITY}, below the OEM packages)")

    svc = sub.add_parser("import-savvycan",
                         help="add a SavvyCAN staging folder (templates/savvycan/) to a source tree")
    svc.add_argument("--staging", type=Path, required=True, help="folder laid out like templates/savvycan/")
    dest = svc.add_mutually_exclusive_group(required=True)
    dest.add_argument("--into", type=Path, help="existing source tree to update")
    dest.add_argument("--out", type=Path, help="new source tree to start from the staging package.json")
    svc.add_argument("--overwrite", action="store_true",
                     help="let captured values replace different values already in the tree (default: keep, report)")
    svc.add_argument("--add-missing-ecus", action="store_true",
                     help="add an unaddressed ECU for every ecu_id the rows reference but neither ecus.csv nor the tree has")

    dbc = sub.add_parser("import-dbc", help="add the broadcast messages of DBC/KCD files to signals.json")
    dbc.add_argument("--dbc", type=Path, action="append", required=True, help="a .dbc or .kcd file (repeatable)")
    dbc.add_argument("--into", type=Path, required=True, help="source tree to update")
    dbc.add_argument("--network", default=None, help="topology.json network id the messages are on")
    dbc.add_argument("--platform", default=None, help="vehicle platform the file is for")
    dbc.add_argument("--transmitter", action="append", default=[], metavar="NODE=ECU_ID",
                     help="map a DBC node name to an ecus.json id (repeatable)")
    dbc.add_argument("--confidence", default="observed", choices=("observed", "unverified"))
    dbc.add_argument("--overwrite", action="store_true", help="replace a message already in signals.json")

    gap = sub.add_parser("gaps", help="list what a source tree lacks that a bus capture can supply")
    gap.add_argument("--tree", type=Path, required=True, help="source tree (read only)")
    gap.add_argument("--find", default=None, help="only ids/names containing this text")
    gap.add_argument("--limit", type=int, default=25, help="rows to print per list (default 25; 0 = all)")
    gap.add_argument("--write-staging", type=Path, default=None,
                     help="new folder: copy templates/savvycan/ and pre-fill the gap rows")
    gap.add_argument("--json", action="store_true", help="print the full lists as JSON")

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


def _print_section_result(report: dict) -> int:
    for warn in report["warnings"]:
        print(f"  warning: {warn}")
    for err in report["errors"]:
        print(f"  error: {err}")
    if report["errors"]:
        print("  the tree was written but does not validate yet; fix the errors above before build")
    return 1 if report["errors"] else 0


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

        if args.command == "import-pdx":
            report = pdx_import.import_pdx(
                pdx_paths=args.pdx, out_dir=args.out, package_id=args.id, name=args.name, version=args.version,
                make=args.make, region=args.region, priority=args.priority, protocols=args.protocol,
                model_name=args.model,
            )
            s = report["stats"]
            print(f"imported {args.id} -> {args.out}")
            print(f"  tier {report['tier']}; modules {s['modules']} ({s['modules_anonymous']} anonymous numeric ids); "
                  f"DTCs {s['dtc_total']} ({s['dtc_described']} described, {s['dtc_numeric']} with numeric code); "
                  f"PIDs {s['pid_total']} ({s['pid_units']} units)")
            print(f"  identical module files (kept; records deduplicated): {s['identical_module_files']}; "
                  f"conflicts left null or omitted: {len(report['conflicts_left_null'])}")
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
            if not report.ok:
                args.out.unlink(missing_ok=True)  # never leave an invalid package behind
                print(f"removed invalid output {args.out}", file=sys.stderr)
            return 0 if report.ok else 1

        if args.command == "generate-families":
            only = None
            if args.only is not None:
                only = [part.strip() for chunk in args.only for part in chunk.split(",") if part.strip()]
                if not only:
                    print("error: --only needs at least one family id", file=sys.stderr)
                    return 2
            results = families.generate_families(
                families_path=args.families, coverage_root=args.coverage_root, only=only, out_root=args.out_root)
            if args.json:
                print(json.dumps(results, indent=2))
                return 0
            for r in results:
                print(f"{r['id']} {r['version']}: tier {r['tier']}; DTCs {r['dtcs']}; PIDs {r['pids']}; "
                      f"ECUs {r['ecus']}; validate {'OK' if r['validate_ok'] else 'FAILED'}")
                print(f"  {r['gseoem']} ({r['bytes']} bytes) sha256 {r['sha256']}")
                for warn in r["warnings"]:
                    print(f"  warning: {warn}")
            print(f"generated {len(results)} package(s)")
            return 0

        if args.command == "normalize":
            pmap = {}
            for item in args.protocol_map:
                token, sep, proto = item.partition("=")
                if not sep or not token.strip():
                    print(f"error: --protocol-map '{item}' must be TOKEN=PROTOCOL", file=sys.stderr)
                    return 2
                pmap[token.strip()] = proto.strip()
            report = automotive.normalize_tree(
                args.src, args.out, regions=args.region, protocol_map=pmap, package_id=args.id,
                version=args.version, transport_topology=not args.no_transport_topology,
                makes=args.make, priority=args.priority)
            print(f"normalized {args.src} -> {args.out} (format {report['format_version']})")
            for change in report["changes"][:40]:
                print(f"  {change}")
            if len(report["changes"]) > 40:
                print(f"  ... {len(report['changes']) - 40} more in import_report.json")
            return _print_section_result(report)

        if args.command == "combine":
            report = automotive.combine_trees(
                args.src, args.out, package_id=args.id, name=args.name, version=args.version, makes=args.make,
                priority=args.priority, text_conflicts="note" if args.note_conflicts else "null")
            c = report["counts"]
            print(f"combined {len(args.src)} trees -> {args.out}")
            print(f"  DTCs {c['dtcs']} ({c['dtc_text_conflicts']} descriptions left null where sources disagree); "
                  f"ECUs {c['ecus']}; PIDs {c['pids']}; services {c['services']}; "
                  f"conflicts listed in import_report.json: {len(report['conflicts'])}")
            return _print_section_result(report)

        if args.command == "import-extended":
            report = automotive.import_extended(args.staging, args.into, add_missing_ecus=args.add_missing_ecus)
            print(f"imported {args.staging} -> {args.into}")
            for name, counts in report["summary"].items():
                print(f"  {name}: {counts['added']} added, {counts['replaced']} replaced")
            return _print_section_result(report)

        if args.command == "import-topology":
            report = automotive.import_topology(
                args.format, args.csv, args.into, add_missing_ecus=args.add_missing_ecus,
                confidence=args.confidence, platforms=args.platform)
            print(f"imported {report['networks']} network(s), {report['nodes']} node(s) -> {args.into}")
            return _print_section_result(report)

        if args.command == "import-opendbc":
            reports = opendbc.import_opendbc(args.opendbc, args.out, brands=args.brand, version=args.version,
                                             priority=args.priority)
            failed = 0
            for r in reports:
                if r["errors"]:
                    failed += 1
                    print(f"{r['brand']}: FAILED: " + "; ".join(r["errors"]), file=sys.stderr)
                    continue
                print(f"{r['package_id']}: {r['ecus']} ECUs ({r['ecus_with_response']} with a response id, "
                      f"{r['sub_addressed']} sub-addressed), {r['vehicles']} vehicle rows, makes {', '.join(r['makes'])}")
                for line in r["conflicts"]:
                    print(f"  conflict: {line}")
            return 1 if failed else 0

        if args.command == "import-savvycan":
            report = savvycan.import_savvycan(args.staging, into=args.into, out=args.out, overwrite=args.overwrite,
                                              add_missing_ecus=args.add_missing_ecus)
            print(f"imported {args.staging} -> {args.into or args.out}")
            for s in report["sessions"]:
                print(f"  session {s['session_id']}: {s['format'] or 'no capture'}, {s['frames']} frames")
            for name, counts in report["summary"].items():
                print(f"  {name}: {counts['added']} added, {counts['updated']} updated")
            for line in report["rejected"]:
                print(f"  rejected: {line}")
            for line in report["conflicts"]:
                print(f"  conflict: {line}")
            print("  full report in import_report.json (savvycan_imports)")
            return _print_section_result(report)

        if args.command == "import-dbc":
            tmap = {}
            for item in args.transmitter:
                node, sep, ecu_id = item.partition("=")
                if not sep or not node.strip() or not ecu_id.strip():
                    print(f"error: --transmitter '{item}' must be NODE=ECU_ID", file=sys.stderr)
                    return 2
                tmap[node.strip()] = ecu_id.strip()
            report = savvycan.import_dbc(args.dbc, args.into, network_id=args.network, platform=args.platform,
                                         transmitters=tmap, confidence=args.confidence, overwrite=args.overwrite)
            for name, info in report["files"].items():
                print(f"  {name}: {info['messages']} message(s)")
            for name, counts in report["summary"].items():
                print(f"  {name}: {counts['added']} added, {counts['replaced']} replaced")
            for line in report["rejected"] + report["conflicts"]:
                print(f"  note: {line}")
            return _print_section_result(report)

        if args.command == "gaps":
            report = savvycan.gaps(args.tree, find=args.find)
            if args.json:
                print(json.dumps(report, indent=2))
            else:
                for key in ("ecus_unaddressed", "pids_no_unit", "pids_no_request", "actuators_no_identifier",
                            "resets_no_identifier"):
                    rows = report[key]
                    print(f"{key}: {len(rows)}")
                    for row in rows[: args.limit or None]:
                        print("  " + ", ".join(f"{k}={v}" for k, v in row.items() if v is not None))
                    if args.limit and len(rows) > args.limit:
                        print(f"  ... {len(rows) - args.limit} more (--limit 0 shows all)")
            if args.write_staging:
                template = Path(__file__).resolve().parent.parent / "templates" / "savvycan"
                savvycan.write_gap_staging(report, template, args.write_staging)
                print(f"wrote staging folder {args.write_staging} (fill in the values and evidence, then import-savvycan)")
            return 0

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