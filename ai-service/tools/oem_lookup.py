"""AI DTC/PID lookup over installed OEM package indexes (ADR-016).

The service reads ``oem-index.db`` read-only, per query, and never parses ``.gseoem`` files or writes the index.
Results are short JSON the model can cite; null fields are omitted so the model cannot invent them.
"""

from __future__ import annotations

import json
import os
import sqlite3
from pathlib import Path
from typing import Any, Optional

from pydantic import BaseModel, Field

from rag.config import Config
from tools.registry import MAX_TOOL_RESULT_CHARS, ToolContext, ToolResult, ToolSource, ToolSpec

_NO_DESCRIPTION = "no description in package"
_NO_INDEX_NOTE = "OEM reference lookup is unavailable: no OEM packages are installed."
_NO_MATCH_NOTE = (
    "No installed OEM package lists this code. It may be a built-in library code or "
    "from a make whose package is not installed. Do not invent a meaning or numeric code."
)
_MAX_MATCHES = 10


# ---------------------------------------------------------------- arguments


class LookupOemDtcArgs(BaseModel):
    code: str = Field(min_length=1, max_length=40, description="Display code (e.g. P3750) or numeric code (e.g. 3750).")
    make: Optional[str] = Field(default=None, min_length=1, max_length=64, description="Make hint for ordering only.")
    package_id: Optional[str] = Field(default=None, min_length=1, max_length=64, description="Restrict to one package.")
    free_text: Optional[str] = Field(default=None, min_length=1, max_length=200, description="Free-text search over code/description/system.")


class LookupOemPidArgs(BaseModel):
    pid_id: str = Field(min_length=1, max_length=40, description="Exact PID identifier.")
    package_id: Optional[str] = Field(default=None, min_length=1, max_length=64, description="Restrict to one package.")
    free_text: Optional[str] = Field(default=None, min_length=1, max_length=200, description="Free-text search over PID id/name/description/unit.")


# ---------------------------------------------------------------- index path / connection


def _resolve_index_path(config: Config) -> Optional[Path]:
    """Return the path to ``oem-index.db`` or None when none is configured and no default exists."""
    if config.oem.index_path.strip():
        return Path(config.oem.index_path.strip())
    root = os.environ.get("GSETECHPRO_OEM_ROOT", "").strip()
    if root:
        return Path(root) / "oem-index.db"
    return Path(os.environ.get("ProgramData", r"C:\ProgramData")) / "GseTechPro" / "oem" / "oem-index.db"


def _open_oem_index(path: Optional[str | Path]) -> Optional[sqlite3.Connection]:
    """Open ``oem-index.db`` read-only and verify schema version 1. Returns None on any problem."""
    if not path:
        return None
    p = Path(path)
    if not p.is_file():
        return None
    try:
        conn = sqlite3.connect(f"file:{p.as_posix()}?mode=ro", uri=True)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA busy_timeout=5000")
        version = conn.execute("PRAGMA user_version").fetchone()
        if version is None or version[0] != 1:
            conn.close()
            return None
        # Sanity-check the tables the queries rely on; a missing table is treated as schema drift.
        for table in ("oem_active", "oem_dtc", "oem_pid"):
            conn.execute(f"SELECT 1 FROM {table} LIMIT 1").fetchone()
        return conn
    except (sqlite3.Error, OSError):
        try:
            conn.close()
        except Exception:
            pass
        return None


# ---------------------------------------------------------------- FTS helper


def _build_match(text: str) -> Optional[str]:
    """Mirror of ``OemPackageIndex.BuildMatch``: quoted prefix terms, ANDed, capped at 16."""
    text = text.strip()
    if not text:
        return None
    terms: list[str] = []
    word: list[str] = []

    def _flush() -> None:
        if word:
            terms.append(f'"{"".join(word)}"*')
            word.clear()

    for ch in text:
        if ch.isalnum():
            word.append(ch)
        else:
            _flush()
    _flush()

    if not terms:
        return None
    return " ".join(terms[:16])


# ---------------------------------------------------------------- formatting


def _format_dtc_match(row: sqlite3.Row) -> dict[str, Any]:
    has_description = row["description"] is not None and str(row["description"]).strip() != ""
    out: dict[str, Any] = {
        "package_id": row["package_id"],
        "version": row["version"],
        "display_code": row["display_code"],
        "numeric_code": row["numeric_code"],
        "has_description": has_description,
    }
    if has_description:
        out["description"] = row["description"]
    else:
        out["description_note"] = _NO_DESCRIPTION
    for key, out_key in (
        ("system_name", "system"),
        ("severity", "severity"),
        ("spn", "spn"),
        ("fmi", "fmi"),
        ("protocol", "protocol"),
        ("source", "source"),
    ):
        val = row[key]
        if val is not None:
            out[out_key] = val
    return out


def _format_pid_match(row: sqlite3.Row) -> dict[str, Any]:
    has_name = row["name"] is not None and str(row["name"]).strip() != ""
    has_description = row["description"] is not None and str(row["description"]).strip() != ""
    out: dict[str, Any] = {
        "package_id": row["package_id"],
        "version": row["version"],
        "pid_id": row["pid_id"],
        "has_name": has_name,
    }
    if has_name:
        out["name"] = row["name"]
    out["has_description"] = has_description
    if has_description:
        out["description"] = row["description"]
    else:
        out["description_note"] = _NO_DESCRIPTION
    for key in ("unit", "scaling_kind", "scale", "scale_offset", "source"):
        val = row[key]
        if val is not None:
            out[key] = val
    return out


def _result(found: bool, matches: list[dict[str, Any]], note: str, sources: tuple[ToolSource, ...]) -> ToolResult:
    payload = {"found": found, "matches": matches, "note": note}
    return ToolResult(found, json.dumps(payload, ensure_ascii=False), sources)


def _trim_matches_to_budget(matches: list[dict[str, Any]], note: str) -> list[dict[str, Any]]:
    """Drop matches from the end until the JSON payload fits the registry's clip budget.

    The registry clips ``ToolResult.content`` to ``MAX_TOOL_RESULT_CHARS``; trimming here
    keeps the JSON valid and avoids dropping partial data mid-string.
    """
    while matches:
        payload = {"found": True, "matches": matches, "note": note}
        if len(json.dumps(payload, ensure_ascii=False)) <= MAX_TOOL_RESULT_CHARS:
            return matches
        matches.pop()
    return []


# ---------------------------------------------------------------- ordering / execution


def _like_pattern(substring: str) -> str:
    """Escaped substring for a LIKE comparison."""
    return substring.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


def _order_clause(make: Optional[str], alias: str = "d") -> tuple[str, list[Any]]:
    """ORDER BY clause: make substring first, then package_id asc, then version desc."""
    if make and make.strip():
        pattern = f"%{_like_pattern(make.strip())}%"
        return (
            f"ORDER BY (LOWER({alias}.package_id) LIKE LOWER(?) ESCAPE '\\') DESC, "
            f"{alias}.package_id ASC, {alias}.version DESC",
            [pattern],
        )
    return f"ORDER BY {alias}.package_id ASC, {alias}.version DESC", []


def _query_dtc(conn: sqlite3.Connection, args: LookupOemDtcArgs, mode: str, term: str) -> list[sqlite3.Row]:
    order_sql, order_params = _order_clause(args.make)
    package_filter = "AND d.package_id = ? " if args.package_id else ""
    package_params: list[Any] = [args.package_id] if args.package_id else []

    if mode == "display":
        sql = (
            "SELECT d.package_id, d.version, d.display_code, d.numeric_code, d.description, d.system_name, "
            "d.severity, d.spn, d.fmi, d.protocol, d.source "
            "FROM oem_dtc d JOIN oem_active a ON a.package_id=d.package_id AND a.version=d.version "
            f"WHERE d.display_code = ? COLLATE NOCASE {package_filter}{order_sql} LIMIT ?"
        )
        params = [term, *package_params, *order_params, _MAX_MATCHES]
    elif mode == "numeric":
        sql = (
            "SELECT d.package_id, d.version, d.display_code, d.numeric_code, d.description, d.system_name, "
            "d.severity, d.spn, d.fmi, d.protocol, d.source "
            "FROM oem_dtc d JOIN oem_active a ON a.package_id=d.package_id AND a.version=d.version "
            f"WHERE d.numeric_code = ? COLLATE NOCASE {package_filter}{order_sql} LIMIT ?"
        )
        params = [term, *package_params, *order_params, _MAX_MATCHES]
    else:  # fts
        sql = (
            "SELECT d.package_id, d.version, d.display_code, d.numeric_code, d.description, d.system_name, "
            "d.severity, d.spn, d.fmi, d.protocol, d.source "
            "FROM oem_dtc d JOIN oem_active a ON a.package_id=d.package_id AND a.version=d.version "
            "JOIN oem_dtc_fts ON oem_dtc_fts.rowid=d.id "
            f"WHERE oem_dtc_fts MATCH ? {package_filter}{order_sql} LIMIT ?"
        )
        params = [term, *package_params, *order_params, _MAX_MATCHES]

    return conn.execute(sql, params).fetchall()


def _query_pid(conn: sqlite3.Connection, args: LookupOemPidArgs, mode: str, term: str) -> list[sqlite3.Row]:
    order_sql, order_params = _order_clause(None, alias="p")  # package_id is a filter, not a make hint
    package_filter = "AND p.package_id = ? " if args.package_id else ""
    package_params: list[Any] = [args.package_id] if args.package_id else []

    if mode == "exact":
        sql = (
            "SELECT p.package_id, p.version, p.pid_id, p.name, p.description, p.unit, p.scaling_kind, "
            "p.scale, p.scale_offset, p.source "
            "FROM oem_pid p JOIN oem_active a ON a.package_id=p.package_id AND a.version=p.version "
            f"WHERE p.pid_id = ? {package_filter}{order_sql} LIMIT ?"
        )
        params = [term, *package_params, *order_params, _MAX_MATCHES]
    else:  # fts
        sql = (
            "SELECT p.package_id, p.version, p.pid_id, p.name, p.description, p.unit, p.scaling_kind, "
            "p.scale, p.scale_offset, p.source "
            "FROM oem_pid p JOIN oem_active a ON a.package_id=p.package_id AND a.version=p.version "
            "JOIN oem_pid_fts ON oem_pid_fts.rowid=p.id "
            f"WHERE oem_pid_fts MATCH ? {package_filter}{order_sql} LIMIT ?"
        )
        params = [term, *package_params, *order_params, _MAX_MATCHES]

    return conn.execute(sql, params).fetchall()


# ---------------------------------------------------------------- handlers


def _lookup_oem_dtc(ctx: ToolContext, args: LookupOemDtcArgs) -> ToolResult:
    assert isinstance(args, LookupOemDtcArgs)
    path = _resolve_index_path(ctx.config)
    conn = _open_oem_index(path)
    if conn is None:
        return ToolResult(False, json.dumps({"found": False, "matches": [], "note": _NO_INDEX_NOTE}, ensure_ascii=False), ())

    try:
        code = " ".join(args.code.split())  # trim + collapse internal whitespace

        # 1. exact display code
        rows = _query_dtc(conn, args, "display", code)
        # 2. exact numeric code
        if not rows:
            rows = _query_dtc(conn, args, "numeric", code)
        # 3. free-text FTS (explicit free_text, else fall back to the supplied code)
        if not rows:
            fts_text = args.free_text if args.free_text else code
            match = _build_match(fts_text)
            if match:
                rows = _query_dtc(conn, args, "fts", match)

        if not rows:
            return _result(False, [], _NO_MATCH_NOTE, ())

        matches = [_format_dtc_match(r) for r in rows]
        note = (
            "Reference content for this make only; NOT confirmation the code applies to this vehicle."
            if args.make and args.make.strip()
            else "Reference content from installed OEM packages; NOT confirmation the code applies to this vehicle."
        )
        matches = _trim_matches_to_budget(matches, note)
        if not matches:
            return _result(False, [], _NO_MATCH_NOTE, ())
        sources = tuple(ToolSource(kind="dtc", display_text=f"{m['package_id']} v{m['version']}") for m in matches)
        return _result(True, matches, note, sources)
    finally:
        conn.close()


def _lookup_oem_pid(ctx: ToolContext, args: LookupOemPidArgs) -> ToolResult:
    assert isinstance(args, LookupOemPidArgs)
    path = _resolve_index_path(ctx.config)
    conn = _open_oem_index(path)
    if conn is None:
        return ToolResult(False, json.dumps({"found": False, "matches": [], "note": _NO_INDEX_NOTE}, ensure_ascii=False), ())

    try:
        # 1. exact PID id
        rows = _query_pid(conn, args, "exact", args.pid_id)
        # 2. free-text FTS
        if not rows:
            fts_text = args.free_text if args.free_text else args.pid_id
            match = _build_match(fts_text)
            if match:
                rows = _query_pid(conn, args, "fts", match)

        if not rows:
            return _result(False, [], _NO_MATCH_NOTE, ())

        matches = [_format_pid_match(r) for r in rows]
        note = "Reference content from installed OEM packages; NOT confirmation the PID applies to this vehicle."
        matches = _trim_matches_to_budget(matches, note)
        if not matches:
            return _result(False, [], _NO_MATCH_NOTE, ())
        sources = tuple(ToolSource(kind="dtc", display_text=f"{m['package_id']} v{m['version']}") for m in matches)
        return _result(True, matches, note, sources)
    finally:
        conn.close()


LOOKUP_OEM_DTC = ToolSpec(
    name="lookup_oem_dtc",
    description=(
        "Look up a DTC in installed OEM packages by display code, numeric code, or free text. "
        "Returns package citations; never implies the code applies to this vehicle."
    ),
    args_model=LookupOemDtcArgs,
    handler=_lookup_oem_dtc,
)

LOOKUP_OEM_PID = ToolSpec(
    name="lookup_oem_pid",
    description=(
        "Look up a PID in installed OEM packages by exact id or free text. "
        "Returns package citations; never implies the PID applies to this vehicle."
    ),
    args_model=LookupOemPidArgs,
    handler=_lookup_oem_pid,
)
