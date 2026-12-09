"""External vendor DTC supplements for ``generate-families``.

The decision table may declare::

    "external_dtc": {"path": "tools/oem_packager/data/wabco_j1939_dtc.json",
                     "format": "wabco_j1939_mdb"}

The normalized dataset is a JSON array of DTC rows (the same shape as
``dtcs.json``).  Vendor rows are merged into the ODX-derived rows by
``display_code`` (case-insensitive): an ODX row always keeps its non-null
values; the vendor row fills null description/numeric/SPN/FMI values.  A
vendor-only code is appended with an explicit source.  Conflict text is reported
by the caller.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

from . import model
from .reference import REPO_ROOT

ALLOWED_FORMATS = ("wabco_j1939_mdb", "dtcs_json", "generic")


class ExternalDtcError(Exception):
    pass


def _resolve(path_text: str) -> Path:
    p = Path(path_text)
    return p if p.is_absolute() else REPO_ROOT / p


def load_rows(family: dict, table: dict) -> tuple[list[dict[str, Any]], str]:
    spec = family.get("external_dtc")
    if not spec:
        return [], ""
    if not isinstance(spec, dict) or not spec.get("path"):
        raise ExternalDtcError(f"{family['id']}: external_dtc needs a path")
    fmt = spec.get("format", "generic")
    if fmt not in ALLOWED_FORMATS:
        raise ExternalDtcError(f"{family['id']}: unknown external_dtc format '{fmt}'")
    path = _resolve(str(spec["path"]))
    if not path.is_file():
        raise ExternalDtcError(f"{family['id']}: external DTC file not found: {path}")
    try:
        raw = json.loads(path.read_text(encoding="utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise ExternalDtcError(f"{family['id']}: external DTC file is invalid JSON ({exc})") from None
    if isinstance(raw, dict):
        # tolerate {"dtcs": [...]} wrappers
        raw = raw.get("dtcs") or raw.get("rows") or []
    if not isinstance(raw, list):
        raise ExternalDtcError(f"{family['id']}: external DTC file must contain a JSON array")
    out: list[dict[str, Any]] = []
    for index, row in enumerate(raw):
        if not isinstance(row, dict):
            continue
        code = row.get("display_code") or row.get("code")
        if not isinstance(code, str) or not code.strip():
            continue
        code = code.strip()
        desc = row.get("description")
        numeric = row.get("numeric_code")
        if numeric is None:
            numeric = row.get("numeric")
        spn = row.get("spn")
        fmi = row.get("fmi")
        protocol = row.get("protocol")
        if protocol is None and (spn is not None or fmi is not None):
            protocol = "j1939"
        out.append({
            "display_code": code,
            "numeric_code": str(numeric) if numeric is not None and str(numeric) != "" else None,
            "description": str(desc).strip() if desc is not None and str(desc).strip() else None,
            "system": row.get("system"),
            "severity": row.get("severity"),
            "spn": spn if isinstance(spn, int) else None,
            "fmi": fmi if isinstance(fmi, int) else None,
            "protocol": protocol if protocol in model.PROTOCOLS else None,
            "source": str(row.get("source") or f"external DTC dataset: {path.name}") + f" (row {index + 1})",
        })
    return out, str(path)


def merge_into(dtcs: list[dict[str, Any]], external: list[dict[str, Any]],
               family_id: str, source: str, conflicts: list[str]) -> tuple[list[dict[str, Any]], int]:
    by = {str(d.get("display_code", "")).upper(): d for d in dtcs}
    added = 0
    for ext in external:
        key = ext["display_code"].upper()
        cur = by.get(key)
        if cur is None:
            by[key] = dict(ext)
            added += 1
            continue
        for field in ("numeric_code", "description", "system", "severity", "spn", "fmi", "protocol"):
            if cur.get(field) is None and ext.get(field) is not None:
                cur[field] = ext[field]
        if cur.get("description") is not None and ext.get("description") is not None \
                and str(cur["description"]).strip().casefold() != str(ext["description"]).strip().casefold():
            conflicts.append(
                f"{ext['display_code']}: external text differs from ODX text; ODX text retained "
                f"({cur['description']!r} vs {ext['description']!r})"
            )
        src = cur.get("source") or ""
        if source not in src:
            cur["source"] = (src + f" || external:{family_id} {source}").strip()
    return list(by.values()), added
