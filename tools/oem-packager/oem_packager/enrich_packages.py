"""Add topology and procedure sections to promoted OEM packages.

Topology is derived from the measured ECU addressing in each package. Procedures
come from the OEM InfoText/Warning/Code Tips extraction JSON. Coding, actuator
and reset rows are intentionally omitted here: the source names are not enough to
produce safe executable templates, so those remain a later, evidence-backed step.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
from datetime import datetime, timezone
from pathlib import Path

from . import model
from .nexiq import safe_id
from .package import build_package, json_bytes, validate_path

PROTO_NET = {
    "uds": ("can", "CAN / UDS"),
    "j1939": ("can", "J1939 CAN"),
    "j1708": ("j1708", "J1708"),
    "obd2": ("can", "OBD-II CAN"),
    "manufacturer": ("other", "Manufacturer bus"),
}


def _load(path: Path, default):
    return json.loads(path.read_text(encoding="utf-8")) if path.is_file() else default


def build_topology(family_id: str, ecus: list[dict]) -> list[dict]:
    nets: dict[str, dict] = {}
    for ecu in ecus:
        for proto in ecu.get("protocols", []) or []:
            if proto not in model.PROTOCOLS:
                continue
            kind, label = PROTO_NET.get(proto, ("other", proto))
            nid = safe_id(f"net_{proto}")
            net = nets.setdefault(nid, {
                "id": nid,
                "name": f"{label}",
                "kind": kind,
                "transport": None,
                "bitrate": None,
                "is_extended": bool(ecu.get("is_extended", False)),
                "functional_request_id": None,
                "gateway_ecu_id": None,
                "platforms": [],
                "nodes": [],
                "confidence": "derived" if ecu.get("request_id") is not None else "unverified",
                "source": f"NEXIQ 26.1.1 extraction for {family_id}; OEM maps / LMTCFG",
            })
            net["nodes"].append({
                "ecu_id": ecu["id"],
                "request_id": ecu.get("request_id"),
                "response_id": ecu.get("response_id"),
                "diag_address": None,
                "confidence": "derived" if ecu.get("request_id") is not None else "unverified",
                "source": f"{ecu['id']}; measured ECU addressing",
            })
    return list(nets.values())


def build_procedures(family_id: str, data_dir: Path, sources: list[str]) -> dict[str, dict]:
    out: dict[str, dict] = {}
    used: set[str] = set()
    for module in sources:
        p = data_dir / f"{module}.json"
        if not p.is_file():
            continue
        mod = json.loads(p.read_text(encoding="utf-8"))
        for doc in mod.get("info_text", []) or []:
            if doc.get("category") == "CodeTips":
                continue
            title = (doc.get("title") or "").strip()
            if not title:
                continue
            base = safe_id(doc.get("id") or f"{module}_{title}")
            pid = base
            n = 1
            while pid in used:
                pid = f"{base[:50]}_{n}"
                n += 1
            used.add(pid)
            steps = [str(x).strip() for x in (doc.get("steps") or []) if str(x).strip()]
            if not steps:
                steps = [str(x).strip() for x in (doc.get("text") or [])[:8] if str(x).strip()]
            out[pid] = {
                "id": pid,
                "name": title,
                "description": " ".join(str(x) for x in (doc.get("text") or [])[:4]).strip() or None,
                "steps": steps,
                "safety_warning_refs": [str(x).strip() for x in (doc.get("warnings") or []) if str(x).strip()],
                "confidence": "source",
                "source": doc.get("source") or f"NEXIQ 26.1.1 {module}",
            }
    return out


def enrich_family(fam: dict, packages: Path, data_dir: Path, out_root: Path) -> dict:
    fid = fam["id"]
    rel = fam["output_dir"].split("/")[-1]
    src = packages / rel
    dst = out_root / rel
    if dst.exists():
        shutil.rmtree(dst)
    shutil.copytree(src, dst)
    for p in dst.glob("*.gseoem"):
        p.unlink()

    manifest = json.loads((dst / "manifest.json").read_text(encoding="utf-8"))
    ecus = json.loads((dst / "ecus.json").read_text(encoding="utf-8"))
    topology = build_topology(fid, ecus)
    procedures = build_procedures(fid, data_dir, fam["sources"])
    if topology:
        (dst / "topology.json").write_bytes(json_bytes(topology))
        manifest["format_version"] = model.EXTENDED_FORMAT_VERSION
    if procedures:
        proc_dir = dst / model.PROCEDURE_DIR
        if proc_dir.exists():
            shutil.rmtree(proc_dir)
        proc_dir.mkdir(parents=True)
        for pid, proc in procedures.items():
            (proc_dir / f"{pid}.json").write_bytes(json_bytes(proc))
        caps = list(manifest.get("capabilities", []))
        if "procedures" not in caps:
            caps.append("procedures")
        manifest["capabilities"] = caps
    version = fam["version"]
    # Bump minor for the added sections.
    major, minor, patch = map(int, version.split("."))
    version = f"{major}.{minor + 1}.0"
    manifest["version"] = version
    manifest["source"] = (manifest.get("source", "").rstrip(".") +
                          f"; topology/procedures added from 26.1.1 extraction {datetime.now(timezone.utc):%Y-%m-%d}.").strip()
    (dst / "manifest.json").write_bytes(json_bytes(manifest))
    gseoem = dst / f"{fid}-{version}.gseoem"
    built = build_package(dst, gseoem)
    rep = validate_path(gseoem)
    if not rep.ok:
        raise RuntimeError(f"{fid}: enriched package does not validate: " + "; ".join(rep.errors))
    return {
        "family": fid, "version": version, "topology_networks": len(topology),
        "procedures": len(procedures), "bytes": built["bytes"],
        "validation_ok": rep.ok, "counts": rep.counts,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Add topology/procedure sections to OEM packages")
    ap.add_argument("--packages", type=Path, default=Path("../../data/oem-packages"))
    ap.add_argument("--data", type=Path, required=True, help="NEXIQ 26.1.1 extraction folder (output/nexiq-odx/data)")
    ap.add_argument("--out", type=Path, default=Path("out/oem-packages-enriched"))
    ap.add_argument("--families", type=Path, default=Path("../../data/oem-packages/families.json"))
    ap.add_argument("--only", default=None)
    args = ap.parse_args(argv)
    table = json.loads(args.families.resolve().read_text(encoding="utf-8"))
    only = {x.strip() for x in args.only.split(",")} if args.only else None
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    reports = []
    for fam in table["families"]:
        if only and fam["id"] not in only:
            continue
        r = enrich_family(fam, args.packages.resolve(), args.data.resolve(), out)
        reports.append(r)
        print(f"{fam['id']}: {r['version']} topology={r['topology_networks']} "
              f"procedures={r['procedures']} valid={r['validation_ok']}", flush=True)
    (out / "ENRICH.json").write_bytes(json_bytes({
        "generated_utc": datetime.now(timezone.utc).isoformat(),
        "reports": reports,
    }))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
