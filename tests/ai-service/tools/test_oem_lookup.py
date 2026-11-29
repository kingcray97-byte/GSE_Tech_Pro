"""ADR-016 OEM DTC/PID lookup tools against a synthetic ``oem-index.db``.

No real packages, no ``Reference/``, no ``data/oem-packages/``. The DDL matches the C# indexer exactly.
"""

from __future__ import annotations

import json
import sqlite3
from pathlib import Path

import pytest

from rag.config import load_config
from tools.oem_lookup import (
    LOOKUP_OEM_DTC,
    LOOKUP_OEM_PID,
    LookupOemDtcArgs,
    LookupOemPidArgs,
    _build_match,
    _lookup_oem_dtc,
    _lookup_oem_pid,
)
from tools.registry import ToolContext

DDL = """
PRAGMA user_version=1;

CREATE TABLE oem_package (
    package_id TEXT NOT NULL, version TEXT NOT NULL, indexed_utc TEXT NOT NULL,
    dtc_count INTEGER NOT NULL, pid_count INTEGER NOT NULL,
    PRIMARY KEY (package_id, version));
CREATE TABLE oem_active (package_id TEXT PRIMARY KEY, version TEXT NOT NULL);
CREATE TABLE oem_dtc (
    id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL,
    display_code TEXT NOT NULL, numeric_code TEXT, description TEXT, system_name TEXT,
    severity TEXT, spn INTEGER, fmi INTEGER, protocol TEXT, source TEXT);
CREATE UNIQUE INDEX ux_oem_dtc_code ON oem_dtc(package_id, version, display_code COLLATE NOCASE);
CREATE INDEX ix_oem_dtc_code ON oem_dtc(display_code COLLATE NOCASE);
CREATE TABLE oem_pid (
    id INTEGER PRIMARY KEY, package_id TEXT NOT NULL, version TEXT NOT NULL,
    pid_id TEXT NOT NULL, name TEXT, description TEXT, unit TEXT, scaling_kind TEXT NOT NULL,
    scale REAL, scale_offset REAL, source TEXT);
CREATE UNIQUE INDEX ux_oem_pid_id ON oem_pid(package_id, version, pid_id);
CREATE VIRTUAL TABLE oem_dtc_fts USING fts5(
    display_code, description, system_name, tokenize='unicode61 remove_diacritics 2');
CREATE VIRTUAL TABLE oem_pid_fts USING fts5(
    pid_id, name, description, unit, tokenize='unicode61 remove_diacritics 2');
"""


def _make_db(tmp_path: Path, *, user_version: int = 1) -> Path:
    db = tmp_path / "oem-index.db"
    conn = sqlite3.connect(db)
    try:
        conn.executescript(DDL)
        if user_version != 1:
            conn.execute(f"PRAGMA user_version={user_version}")
    finally:
        conn.close()
    return db


def _ctx(db: Path) -> ToolContext:
    return ToolContext(db_path=None, config=load_config(None, overrides={"oem.index_path": str(db)}))


def _insert_dtc(conn: sqlite3.Connection, package_id: str, version: str, display_code: str, **kwargs) -> None:
    defaults = {
        "numeric_code": None,
        "description": None,
        "system_name": None,
        "severity": None,
        "spn": None,
        "fmi": None,
        "protocol": None,
        "source": None,
    }
    defaults.update(kwargs)
    cur = conn.execute(
        """INSERT INTO oem_dtc(package_id, version, display_code, numeric_code, description,
           system_name, severity, spn, fmi, protocol, source)
           VALUES(?,?,?,?,?,?,?,?,?,?,?)""",
        (package_id, version, display_code, defaults["numeric_code"], defaults["description"],
         defaults["system_name"], defaults["severity"], defaults["spn"], defaults["fmi"],
         defaults["protocol"], defaults["source"]),
    )
    rowid = cur.lastrowid
    conn.execute(
        "INSERT INTO oem_dtc_fts(rowid, display_code, description, system_name) VALUES(?,?,?,?)",
        (rowid, display_code, defaults["description"], defaults["system_name"]),
    )


def _insert_pid(conn: sqlite3.Connection, package_id: str, version: str, pid_id: str, **kwargs) -> None:
    defaults = {
        "name": None,
        "description": None,
        "unit": None,
        "scaling_kind": "linear",
        "scale": None,
        "scale_offset": None,
        "source": None,
    }
    defaults.update(kwargs)
    cur = conn.execute(
        """INSERT INTO oem_pid(package_id, version, pid_id, name, description, unit,
           scaling_kind, scale, scale_offset, source)
           VALUES(?,?,?,?,?,?,?,?,?,?)""",
        (package_id, version, pid_id, defaults["name"], defaults["description"], defaults["unit"],
         defaults["scaling_kind"], defaults["scale"], defaults["scale_offset"], defaults["source"]),
    )
    rowid = cur.lastrowid
    conn.execute(
        "INSERT INTO oem_pid_fts(rowid, pid_id, name, description, unit) VALUES(?,?,?,?,?)",
        (rowid, pid_id, defaults["name"], defaults["description"], defaults["unit"]),
    )


def _insert_active(conn: sqlite3.Connection, package_id: str, version: str) -> None:
    conn.execute("INSERT OR REPLACE INTO oem_active(package_id, version) VALUES(?,?)", (package_id, version))


def _payload(result) -> dict:
    assert result.ok is True, result.content
    return json.loads(result.content)


# ---------------------------------------------------------------- build_match


def test_build_match_mirrors_csharp_quoted_prefix_terms():
    assert _build_match("P-3750") == '"P"* "3750"*'
    assert _build_match("engine  fault") == '"engine"* "fault"*'
    assert _build_match("a b c d e f g h i j k l m n o p q") == " ".join(f'"{w}"*' for w in "a b c d e f g h i j k l m n o p".split())
    assert _build_match("!!!") is None
    assert _build_match("  ") is None


# ---------------------------------------------------------------- description present / absent


def test_dtc_with_description_returns_has_description_true_and_text(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "paccar", "1.0.0")
        _insert_dtc(conn, "paccar", "1.0.0", "P3750", numeric_code="3750",
                    description="Fuel pressure low.", system_name="Fuel", severity="Minor",
                    spn=94, fmi=3, protocol="J1939", source="Paccar TRP p.12")
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="P3750"))
    payload = _payload(result)
    assert payload["found"] is True
    assert len(payload["matches"]) == 1
    m = payload["matches"][0]
    assert m["has_description"] is True
    assert m["description"] == "Fuel pressure low."
    assert m["system"] == "Fuel"
    assert m["severity"] == "Minor"
    assert m["spn"] == 94
    assert m["fmi"] == 3
    assert m["protocol"] == "J1939"
    assert m["source"] == "Paccar TRP p.12"
    assert len(result.sources) == 1
    assert result.sources[0].kind == "dtc"
    assert result.sources[0].display_text == "paccar v1.0.0"


def test_dtc_without_description_omits_description_and_notes_no_description(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "paccar", "1.0.0")
        _insert_dtc(conn, "paccar", "1.0.0", "P3750", numeric_code="3750")
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="P3750"))
    payload = _payload(result)
    m = payload["matches"][0]
    assert m["has_description"] is False
    assert "description" not in m
    assert "no description in package" in result.content
    assert result.sources[0].display_text == "paccar v1.0.0"


# ---------------------------------------------------------------- same numeric code in two packages


def test_numeric_code_in_two_packages_returns_both_with_make_hint_first(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "allison", "2.0.0")
        _insert_active(conn, "paccar", "1.0.0")
        _insert_dtc(conn, "allison", "2.0.0", "A3750", numeric_code="3750",
                    description="Allison transmission code.")
        _insert_dtc(conn, "paccar", "1.0.0", "P3750", numeric_code="3750",
                    description="Paccar fuel code.")
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="3750", make="paccar"))
    payload = _payload(result)
    assert payload["found"] is True
    assert [m["package_id"] for m in payload["matches"]] == ["paccar", "allison"]
    assert payload["matches"][0]["display_code"] == "P3750"
    assert payload["matches"][1]["display_code"] == "A3750"
    assert len(result.sources) == 2
    assert result.sources[0].display_text == "paccar v1.0.0"


# ---------------------------------------------------------------- PID


def test_pid_with_unit_none_does_not_invent_a_unit(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "cummins", "1.0.0")
        _insert_pid(conn, "cummins", "1.0.0", "PID110", name="Engine Coolant Temp",
                    description="Coolant temperature.", scaling_kind="linear")
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_pid(_ctx(db), LookupOemPidArgs(pid_id="PID110"))
    payload = _payload(result)
    m = payload["matches"][0]
    assert m["has_name"] is True
    assert m["name"] == "Engine Coolant Temp"
    assert m["has_description"] is True
    assert "unit" not in m
    assert m["scaling_kind"] == "linear"


def test_pid_without_description_notes_no_description(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "cummins", "1.0.0")
        _insert_pid(conn, "cummins", "1.0.0", "PID110", name="Engine Coolant Temp",
                    unit="°C", scaling_kind="linear", scale=1.0, scale_offset=-40.0)
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_pid(_ctx(db), LookupOemPidArgs(pid_id="PID110"))
    payload = _payload(result)
    m = payload["matches"][0]
    assert m["has_description"] is False
    assert "description" not in m
    assert "no description in package" in result.content
    assert m["unit"] == "°C"
    assert m["scale"] == 1.0
    assert m["scale_offset"] == -40.0


# ---------------------------------------------------------------- missing / bad index


def test_missing_index_returns_unavailable_and_does_not_create_file(tmp_path: Path):
    missing = tmp_path / "does-not-exist" / "oem-index.db"
    assert not missing.exists()
    result = _lookup_oem_dtc(_ctx(missing), LookupOemDtcArgs(code="P3750"))
    assert result.ok is False
    assert "unavailable" in result.content and "no OEM packages are installed" in result.content
    assert not missing.exists()


def test_wrong_user_version_returns_unavailable_with_no_partial_results(tmp_path: Path):
    db = _make_db(tmp_path, user_version=99)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "paccar", "1.0.0")
        _insert_dtc(conn, "paccar", "1.0.0", "P3750", numeric_code="3750",
                    description="Should not be returned.")
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="P3750"))
    assert result.ok is False
    assert "unavailable" in result.content
    payload = json.loads(result.content)
    assert payload["found"] is False
    assert payload["matches"] == []


# ---------------------------------------------------------------- FTS


def test_fts_prefix_match_on_partial_word_and_on_p_3750(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        _insert_active(conn, "paccar", "1.0.0")
        _insert_active(conn, "allison", "2.0.0")
        # Partial-word match: "P375" should hit "P3750XB" via prefix.
        _insert_dtc(conn, "paccar", "1.0.0", "P3750XB", numeric_code="3750XB",
                    description="Paccar extended code.")
        # Hyphen split match: "P-3750" -> terms "P"* and "3750"*, hits "P-3750-A" tokens.
        _insert_dtc(conn, "allison", "2.0.0", "P-3750-A", numeric_code="3750A",
                    description="Allison hyphenated code.")
        conn.commit()
    finally:
        conn.close()

    partial = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="P375"))
    payload = _payload(partial)
    assert payload["found"] is True
    assert any(m["display_code"] == "P3750XB" for m in payload["matches"])

    hyphen = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="P-3750"))
    payload = _payload(hyphen)
    assert payload["found"] is True
    assert any(m["display_code"] == "P-3750-A" for m in payload["matches"])


# ---------------------------------------------------------------- clipping


def test_many_matches_clipped_gracefully(tmp_path: Path):
    db = _make_db(tmp_path)
    conn = sqlite3.connect(db)
    try:
        for i in range(10):
            pkg = f"make{i:02d}"
            _insert_active(conn, pkg, "1.0.0")
            _insert_dtc(
                conn, pkg, "1.0.0", f"X{i:04d}", numeric_code="9999",
                description=f"This is a deliberately long description number {i} that exceeds sixty characters.",
                system_name="Engine", severity="Major", source="OEM doc",
            )
        conn.commit()
    finally:
        conn.close()

    result = _lookup_oem_dtc(_ctx(db), LookupOemDtcArgs(code="9999"))
    assert result.ok is True
    # Must be valid JSON after the registry's 1500-char clip — the tool trims whole matches first.
    payload = json.loads(result.content)
    assert payload["found"] is True
    assert len(payload["matches"]) < 10
    assert all("package_id" in m and "version" in m for m in payload["matches"])
    assert len(result.sources) == len(payload["matches"])


# ---------------------------------------------------------------- registry wiring


def test_tools_are_registered():
    from tools.catalog import default_registry

    reg = default_registry()
    assert "lookup_oem_dtc" in reg.names()
    assert "lookup_oem_pid" in reg.names()
    dtc = reg.get("lookup_oem_dtc")
    assert dtc is not None and dtc.available is True
    pid = reg.get("lookup_oem_pid")
    assert pid is not None and pid.available is True
