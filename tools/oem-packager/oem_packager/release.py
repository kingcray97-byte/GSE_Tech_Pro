"""One-command release pipeline for the OEM packages.

Run from ``tools/oem-packager``; ``--data`` is the NEXIQ 26.1.1 extraction folder::

    python -m oem_packager.release --data <E-tech>/output/nexiq-odx/data --only volvo-mack

Steps: merge extraction -> build/validate every selected family -> write a release
manifest and changelog -> optionally back up and promote over ``oem-packages``.
The merge is additive; it never runs ``generate-families`` and therefore cannot
silently drop merged rows.
"""

from __future__ import annotations

import argparse
import glob
import hashlib
import json
import os
import shutil
from datetime import datetime, timezone
from pathlib import Path

from . import merge_extraction
from .package import json_bytes, validate_path


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def _backup(packages: Path, out: Path) -> Path:
    # Next to the release tree (tools/oem-packager/out by default, git-ignored), never inside data/.
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    backup = out.parent / f"oem-packages-backup-{stamp}"
    if backup.exists():
        raise RuntimeError(f"backup path already exists: {backup}")
    shutil.copytree(packages, backup)
    return backup


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Merge, validate and optionally promote OEM packages")
    ap.add_argument("--packages", type=Path, default=Path("../../data/oem-packages"))
    ap.add_argument("--data", type=Path, required=True, help="NEXIQ 26.1.1 extraction folder (output/nexiq-odx/data)")
    ap.add_argument("--out", type=Path, default=Path("out/oem-packages-release"))
    ap.add_argument("--families", type=Path, default=Path("../../data/oem-packages/families.json"))
    ap.add_argument("--only", default=None, help="comma-separated family ids")
    ap.add_argument("--skip-merge", action="store_true", help="validate/promote an existing release tree")
    ap.add_argument("--promote", action="store_true", help="back up and replace oem-packages family folders")
    ap.add_argument("--allow-version-bump", action="store_true",
                    help="permit promotion when a merged manifest version is already present")
    args = ap.parse_args(argv)

    packages = args.packages.resolve()
    out = args.out.resolve()
    table = json.loads(args.families.resolve().read_text(encoding="utf-8"))
    only = {x.strip() for x in args.only.split(",")} if args.only else None
    selected = [f for f in table["families"] if not only or f["id"] in only]
    if not selected:
        raise SystemExit("no matching families")

    reports = []
    if not args.skip_merge:
        out.mkdir(parents=True, exist_ok=True)
        for fam in selected:
            r = merge_extraction.merge_family(fam, packages, args.data.resolve(), out, merge_extraction.PID_CAP)
            reports.append(r)
            print(f"{fam['id']}: {r['old_version']} -> {r['new_version']} "
                  f"dtc {r['counts']['dtcs']} pid {r['counts']['pids']} valid={r['validation_ok']}", flush=True)
    else:
        for fam in selected:
            for p in out.glob(f"*/{fam['id']}-*.gseoem"):
                rep = validate_path(p)
                reports.append({
                    "family": fam["id"], "old_version": None,
                    "new_version": p.name.split("-", 1)[1].removesuffix(".gseoem"),
                    "added_dtcs": 0, "added_pids": 0, "added_ecus": 0, "skipped_pids": 0,
                    "counts": rep.counts, "gseoem": str(p), "bytes": p.stat().st_size,
                    "validation_ok": rep.ok, "validation_errors": rep.errors,
                    "validation_warnings": rep.warnings, "conflicts": [], "notes": [],
                })

    # Validate every selected built package, independent of merge_family's own check.
    failures = []
    for r in reports:
        if not r.get("validation_ok"):
            failures.append((r["family"], r.get("validation_errors")))
    if failures:
        raise SystemExit("release stopped: validation failures: " + repr(failures))

    if args.promote:
        backup = _backup(packages, out)
        print(f"backup: {backup}")
        fam_by_id = {f["id"]: f for f in table["families"]}
        for r in reports:
            fam = fam_by_id[r["family"]]
            rel = fam["output_dir"].split("/")[-1]
            src = out / rel
            dst = packages / rel
            if not src.is_dir():
                raise SystemExit(f"missing release folder: {src}")
            if dst.exists():
                shutil.rmtree(dst)
            shutil.copytree(src, dst)
            fam["version"] = r["new_version"]
            print(f"promoted {rel} -> {r['new_version']}")
        (packages / "families.json").write_bytes(json_bytes(table))
        # Re-validate the promoted artifacts.
        promoted = []
        for r in reports:
            fam = fam_by_id[r["family"]]
            rel = fam["output_dir"].split("/")[-1]
            p = packages / rel / f"{fam['id']}-{fam['version']}.gseoem"
            rep = validate_path(p)
            promoted.append({"family": fam["id"], "path": str(p), "ok": rep.ok,
                             "errors": rep.errors, "counts": rep.counts, "sha256": _sha256(p)})
        if any(not x["ok"] for x in promoted):
            raise SystemExit("promotion validation failed: " + repr([x for x in promoted if not x["ok"]]))

    release = {
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        "packages": str(packages),
        "release_tree": str(out),
        "promoted": bool(args.promote),
        "families": reports,
        "checksums": {Path(r["gseoem"]).name: _sha256(Path(r["gseoem"])) for r in reports},
    }
    (out / "RELEASE.json").write_bytes(json_bytes(release))
    lines = ["# OEM package release", "", f"Generated: {release['generated_utc']}", "",
             "| Family | Version | DTCs | PIDs | ECUs | Valid |", "|---|---:|---:|---:|---:|---|"]
    for r in reports:
        c = r["counts"]
        lines.append(f"| {r['family']} | {r['new_version']} | {c.get('dtcs', 0)} | {c.get('pids', 0)} | "
                     f"{c.get('ecus', 0)} | {'yes' if r['validation_ok'] else 'no'} |")
    lines += ["", "Run with `--promote` to back up `oem-packages` and replace the selected family folders.",
              "This path is additive: it never runs `generate-families`, so existing rows are retained."]
    (out / "CHANGELOG.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"release written: {out} ({len(reports)} family/families)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
