"""Import ODX/PDX modules into a single-family source tree (import-pdx), mirroring source.import_nexiq.

Writes the same layout as the NEXIQ import (manifest.json, ecus.json, dtcs.json, pids.json, services.json,
vehicles.json and import_report.json). The content is checked against the same schema rules as a built package, and
against the loader size limits, before anything is written. An import refuses rather than writes invalid content.
Tier is computed from the content (ADR-015 section 4), never asserted.
"""

from __future__ import annotations

from pathlib import Path

from . import model, odx, source, validate
from .package import MAX_ENTRY_BYTES, MAX_TOTAL_BYTES, PackageError, json_bytes


def check_loader_limits(files: dict) -> None:
    """Refuse content the tablet loader would reject (32 MiB per entry, 64 MiB total;
    the app loader itself allows 64 MiB per file and 256 MiB per package).

    A single family fits. The whole 230-module coverage does not, so it must be split into one package per family.
    """
    sizes = {name: len(json_bytes(obj)) for name, obj in files.items()}
    too_big = [f"{name} is {size} bytes (limit {MAX_ENTRY_BYTES})" for name, size in sizes.items()
               if size > MAX_ENTRY_BYTES]
    total = sum(sizes.values())
    if too_big or total > MAX_TOTAL_BYTES:
        detail = "; ".join(too_big) or f"total {total} bytes (limit {MAX_TOTAL_BYTES})"
        raise PackageError(f"content exceeds the loader size limits: {detail}. "
                           "Import fewer modules per package (one package per family).")


def import_pdx(*, pdx_paths: list[Path], out_dir: Path, package_id: str, name: str, version: str, make: str,
               region: str, priority: int, protocols: list[str], model_name: str | None = None) -> dict:
    problem = validate.id_problem(package_id, manifest=True)
    if problem:
        raise PackageError(f"package id '{package_id}' {problem}")
    if not pdx_paths:
        raise PackageError("import-pdx needs at least one --pdx")
    if not model.SEMVER_RE.match(version):
        raise PackageError(f"version '{version}' is not SemVer major.minor.patch")
    for proto in protocols:
        if proto not in model.PROTOCOLS:
            raise PackageError(f"unknown protocol '{proto}' (allowed: {', '.join(model.PROTOCOLS)})")
    protocols = list(dict.fromkeys(protocols))

    # Every source is read first, so one bad input refuses the whole import and names the file.
    sources = [odx.read_source(Path(p)) for p in dict.fromkeys(str(Path(p)) for p in pdx_paths)]
    model_name = model_name or name
    mapped = odx.map_sources(sources, protocols=protocols, make=make, model_name=model_name, region=region)

    tier = source.compute_tier(mapped.pids, mapped.ecus)
    labels = ", ".join(s.label for s in sources)
    manifest = source.build_manifest(
        package_id=package_id, name=name, version=version, tier=tier, make=make, region=region,
        priority=priority, protocols=protocols,
        source=(f"ODX 2.2 PDX/ODX-D modules (developer-side import, {labels}); "
                "vendor pipeline output; no vendor binaries bundled; Reference/ not copied"),
        coverage_note=odx.coverage_note(mapped.stats, tier),
    )

    # The same rules the built package is checked against: refuse here, not after a bad write.
    m_errors, _ = validate.validate_manifest(manifest)
    c_errors, _ = validate.validate_content(manifest, {
        "ecus.json": mapped.ecus, "dtcs.json": mapped.dtcs, "pids.json": mapped.pids,
        "services.json": [], "vehicles.json": mapped.vehicles,
    })
    if m_errors or c_errors:
        raise PackageError("imported content is invalid:\n  " + "\n  ".join(m_errors + c_errors))
    check_loader_limits({
        "ecus.json": mapped.ecus, "dtcs.json": mapped.dtcs, "pids.json": mapped.pids,
        "vehicles.json": mapped.vehicles, model.MANIFEST_NAME: manifest,
    })

    report = dict(mapped.report, package_id=package_id, tier=tier)
    source.write_tree(out_dir, manifest=manifest, ecus=mapped.ecus, dtcs=mapped.dtcs, pids=mapped.pids,
                      services=[], vehicles=mapped.vehicles,
                      extras={"import_report.json": json_bytes(report)})
    return report
