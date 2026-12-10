"""Installed OEM packages in the repair recommender (ADR-010 amendment 2026-12-09, ADR-016 index).

Two jobs, both read-only on ``oem-index.db`` (the C# OemPackageIndex is its only writer):

1. **DTC identity.** Two recorded DTCs count as the same fault when a published standard or an installed package
   says so: a J1939 code with a recorded SPN and FMI is that SPN/FMI pair; any other code that the active packages
   map to exactly one fault (by display code or numeric code) takes that fault's identity. Anything unknown or
   ambiguous keeps the ADR-010 identity ``(lower(trim(code)), lower(trim(protocol)))``. No index = today's rule.
2. **References.** What the active packages say about the trigger work order's codes, cited by package and
   version. Reference content only, never confirmation that a code applies to this unit; nothing is invented
   (a row without a description says so).
"""

from __future__ import annotations

import json
import os
import sqlite3
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Optional

from recommender.scoring import normalize_text

# Identity tags start with '#', which a recorded (code, protocol) pair never produces in practice.
_SPN_FMI = "#spn-fmi"
_OEM = "#oem"
_J1939 = "j1939"

MAX_REFERENCES_PER_CODE = 3
MAX_REFERENCES = 20
NO_DESCRIPTION = "no description in package"
REFERENCE_NOTE = "Reference content from installed OEM packages; NOT confirmation the code applies to this unit."

_DTC_COLUMNS = (
    "d.package_id, d.version, d.display_code, d.numeric_code, d.description, d.system_name, "
    "d.severity, d.spn, d.fmi, d.protocol, d.source"
)


# ---------------------------------------------------------------- index path / connection (shared with tools)


def resolve_index_path(config: Any) -> Optional[Path]:
    """``oem-index.db`` path: config ``oem.index_path``, else ``GSETECHPRO_OEM_ROOT``, else ProgramData."""
    configured = getattr(getattr(config, "oem", None), "index_path", "") or ""
    if configured.strip():
        return Path(configured.strip())
    root = os.environ.get("GSETECHPRO_OEM_ROOT", "").strip()
    if root:
        return Path(root) / "oem-index.db"
    return Path(os.environ.get("ProgramData", r"C:\ProgramData")) / "GseTechPro" / "oem" / "oem-index.db"


def open_oem_index(path: Optional[str | Path]) -> Optional[sqlite3.Connection]:
    """Open ``oem-index.db`` read-only and verify schema version 1. Returns None on any problem."""
    if not path:
        return None
    p = Path(path)
    if not p.is_file():
        return None
    conn: Optional[sqlite3.Connection] = None
    try:
        conn = sqlite3.connect(f"file:{p.as_posix()}?mode=ro", uri=True)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA busy_timeout=5000")
        version = conn.execute("PRAGMA user_version").fetchone()
        if version is None or version[0] != 1:
            conn.close()
            return None
        # A missing table is schema drift: treat the index as absent.
        for table in ("oem_active", "oem_dtc", "oem_pid"):
            conn.execute(f"SELECT 1 FROM {table} LIMIT 1").fetchone()
        return conn
    except (sqlite3.Error, OSError):
        if conn is not None:
            try:
                conn.close()
            except sqlite3.Error:
                pass
        return None


# ---------------------------------------------------------------- recorded DTCs


@dataclass(frozen=True)
class RecordedDtc:
    """One ``dtcs`` row as the recommender needs it."""

    code: str
    protocol: str
    spn: Optional[int] = None
    fmi: Optional[int] = None

    @staticmethod
    def from_row(row: Any) -> "RecordedDtc":
        return RecordedDtc(
            code=row["code"] or "",
            protocol=row["protocol"] or "",
            spn=_int_or_none(row["spn"]),
            fmi=_int_or_none(row["fmi"]),
        )

    @property
    def plain_key(self) -> tuple[str, str]:
        """The ADR-010 §3 identity."""
        return (normalize_text(self.code), normalize_text(self.protocol))

    @property
    def j1939_key(self) -> Optional[tuple[str, str]]:
        if normalize_text(self.protocol) == _J1939 and self.spn is not None and self.fmi is not None:
            return _spn_fmi_key(self.spn, self.fmi)
        return None


def _int_or_none(value: Any) -> Optional[int]:
    if value is None or isinstance(value, bool):
        return None
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _spn_fmi_key(spn: int, fmi: int) -> tuple[str, str]:
    return (_SPN_FMI, f"{spn}/{fmi}")


def _row_identity(row: sqlite3.Row) -> tuple[str, str]:
    spn, fmi = _int_or_none(row["spn"]), _int_or_none(row["fmi"])
    if spn is not None and fmi is not None:
        return _spn_fmi_key(spn, fmi)
    return (_OEM, normalize_text(row["display_code"]))


# ---------------------------------------------------------------- identity resolver


class DtcIdentity:
    """Maps recorded DTCs to identities. Call ``prime`` with a batch first; ``key`` never queries on its own."""

    def __init__(self, conn: Optional[sqlite3.Connection]):
        self._conn = conn
        self._by_code: dict[str, set[tuple[str, str]]] = {}  # normalized code -> identities of matching rows
        self._primed: set[str] = set()

    @property
    def has_index(self) -> bool:
        return self._conn is not None

    def prime(self, dtcs: Iterable[RecordedDtc]) -> None:
        """One read of the active package rows for every not-yet-seen code in the batch."""
        if self._conn is None:
            return
        codes = sorted({normalize_text(d.code) for d in dtcs if d.j1939_key is None} - self._primed)
        codes = [c for c in codes if c]
        if not codes:
            return
        self._primed.update(codes)
        payload = json.dumps(codes)
        rows = self._conn.execute(
            f"SELECT {_DTC_COLUMNS} FROM oem_dtc d "
            "JOIN oem_active a ON a.package_id = d.package_id AND a.version = d.version "
            "WHERE lower(trim(d.display_code)) IN (SELECT value FROM json_each(?)) "
            "   OR lower(trim(d.numeric_code)) IN (SELECT value FROM json_each(?))",
            (payload, payload),
        ).fetchall()
        wanted = set(codes)
        for row in rows:
            identity = _row_identity(row)
            for field in ("display_code", "numeric_code"):
                value = normalize_text(row[field])
                if value in wanted:
                    self._by_code.setdefault(value, set()).add(identity)

    def key(self, dtc: RecordedDtc) -> tuple[str, str]:
        j1939 = dtc.j1939_key
        if j1939 is not None:
            return j1939
        identities = self._by_code.get(normalize_text(dtc.code))
        if identities is not None and len(identities) == 1:
            return next(iter(identities))
        return dtc.plain_key  # unknown, ambiguous across packages, or no index

    def keys(self, dtcs: Iterable[RecordedDtc]) -> frozenset[tuple[str, str]]:
        return frozenset(self.key(d) for d in dtcs)


# ---------------------------------------------------------------- references


def _like_escape(text: str) -> str:
    return text.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


def _format_reference(dtc: RecordedDtc, row: sqlite3.Row) -> dict[str, Any]:
    description = row["description"]
    has_description = description is not None and str(description).strip() != ""
    out: dict[str, Any] = {
        "code": dtc.code,
        "protocol": dtc.protocol,
        "package_id": row["package_id"],
        "version": row["version"],
        "display_code": row["display_code"],
        "has_description": has_description,
    }
    if row["numeric_code"] is not None:
        out["numeric_code"] = row["numeric_code"]
    if has_description:
        out["description"] = description
    else:
        out["description_note"] = NO_DESCRIPTION
    for key, out_key in (
        ("system_name", "system"),
        ("severity", "severity"),
        ("spn", "spn"),
        ("fmi", "fmi"),
        ("source", "source"),
    ):
        if row[key] is not None:
            out[out_key] = row[key]
    return out


def lookup_references(
    conn: Optional[sqlite3.Connection], dtcs: Iterable[RecordedDtc], make: Optional[str]
) -> list[dict[str, Any]]:
    """Active package rows for each recorded code: exact display code, then numeric code, then J1939 SPN/FMI.

    Packages whose id contains the unit's make come first, then package id, then newest version. At most
    ``MAX_REFERENCES_PER_CODE`` per code and ``MAX_REFERENCES`` in all; the order of ``dtcs`` is kept.
    """
    if conn is None:
        return []
    make_norm = normalize_text(make)
    if make_norm:
        order = "ORDER BY (lower(d.package_id) LIKE ? ESCAPE '\\') DESC, d.package_id ASC, d.version DESC"
        order_params: list[Any] = [f"%{_like_escape(make_norm)}%"]
    else:
        order = "ORDER BY d.package_id ASC, d.version DESC"
        order_params = []
    base = (
        f"SELECT {_DTC_COLUMNS} FROM oem_dtc d "
        "JOIN oem_active a ON a.package_id = d.package_id AND a.version = d.version WHERE "
    )

    out: list[dict[str, Any]] = []
    seen_codes: set[tuple[str, str, Optional[int], Optional[int]]] = set()
    for dtc in dtcs:
        ident = (normalize_text(dtc.code), normalize_text(dtc.protocol), dtc.spn, dtc.fmi)
        if ident in seen_codes:
            continue
        seen_codes.add(ident)
        code = " ".join(dtc.code.split())
        rows: list[sqlite3.Row] = []
        if code:
            rows = conn.execute(
                base + f"d.display_code = ? COLLATE NOCASE {order} LIMIT ?",
                [code, *order_params, MAX_REFERENCES_PER_CODE],
            ).fetchall()
            if not rows:
                rows = conn.execute(
                    base + f"d.numeric_code = ? COLLATE NOCASE {order} LIMIT ?",
                    [code, *order_params, MAX_REFERENCES_PER_CODE],
                ).fetchall()
        if not rows and dtc.j1939_key is not None:
            rows = conn.execute(
                base + f"d.spn = ? AND d.fmi = ? {order} LIMIT ?",
                [dtc.spn, dtc.fmi, *order_params, MAX_REFERENCES_PER_CODE],
            ).fetchall()
        for row in rows:
            if len(out) >= MAX_REFERENCES:
                return out
            out.append(_format_reference(dtc, row))
    return out
