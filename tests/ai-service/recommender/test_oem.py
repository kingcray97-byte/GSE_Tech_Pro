"""Installed OEM packages in the recommender (ADR-010 amendment 2026-12-09).

Synthetic package ids, codes and descriptions only: no real packages, no Reference/, no data/oem-packages/.
The oem-index.db DDL matches the C# OemPackageIndex exactly (same as tests/ai-service/tools/test_oem_lookup.py).
"""

from __future__ import annotations

import sqlite3
from pathlib import Path

import pytest

from recommender import run_repair_history_search
from recommender.oem import (
    MAX_REFERENCES,
    MAX_REFERENCES_PER_CODE,
    NO_DESCRIPTION,
    DtcIdentity,
    RecordedDtc,
    open_oem_index,
)
from support import NOW, make_models, open_trigger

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


class OemIndex:
    def __init__(self, path: Path):
        self.path = path
        conn = sqlite3.connect(path)
        conn.executescript(DDL)
        conn.close()

    def package(self, package_id: str, version: str = "1.0.0", *, active: bool = True) -> None:
        conn = sqlite3.connect(self.path)
        with conn:
            conn.execute(
                "INSERT INTO oem_package VALUES (?,?,?,?,?)", (package_id, version, "2026-12-01T00:00:00Z", 0, 0)
            )
            if active:
                conn.execute("INSERT OR REPLACE INTO oem_active VALUES (?,?)", (package_id, version))
        conn.close()

    def dtc(self, package_id: str, display: str, numeric: str | None = None, *, version: str = "1.0.0",
            description: str | None = None, system: str | None = None, spn: int | None = None,
            fmi: int | None = None) -> None:
        conn = sqlite3.connect(self.path)
        with conn:
            conn.execute(
                "INSERT INTO oem_dtc (package_id, version, display_code, numeric_code, description, system_name, "
                "spn, fmi, source) VALUES (?,?,?,?,?,?,?,?,?)",
                (package_id, version, display, numeric, description, system, spn, fmi, "synthetic"),
            )
        conn.close()


@pytest.fixture
def oem(tmp_path: Path) -> OemIndex:
    return OemIndex(tmp_path / "oem-index.db")


def run(db, wo, oem_index: OemIndex | None = None):
    return run_repair_history_search(
        db.path, wo, now=NOW, oem_index_path=oem_index.path if oem_index is not None else None
    )


def _by_description(out):
    return {c["repair_description"]: c for c in out["candidates"]}


def _dtc_only_case(db, *, trigger_code, past_code, trigger_protocol="manufacturer", past_protocol="manufacturer",
                   trigger_spn=None, trigger_fmi=None, past_spn=None, past_fmi=None):
    """A trigger and one closed case that share nothing but (maybe) the DTC: similarity is 1.0 or 0.0."""
    m = make_models(db.seed)
    trigger, asset = open_trigger(db.seed, m["m1"])
    db.seed.dtc(trigger, trigger_code, trigger_protocol, spn=trigger_spn, fmi=trigger_fmi)
    past = db.seed.closed_case(asset, "Replace solenoid", system=None, days_ago=10)
    db.seed.dtc(past, past_code, past_protocol, spn=past_spn, fmi=past_fmi)
    return trigger


# ---------------------------------------------------------------- no index = ADR-010 as before


def test_without_an_index_identity_is_code_and_protocol_and_no_references(db):
    trigger = _dtc_only_case(db, trigger_code="P3750", past_code="3750")
    out = run(db, trigger)
    assert _by_description(out)["Replace solenoid"]["similarity_score"] == 0.0
    assert out["oem_references"] == []


def test_missing_or_wrong_version_index_is_ignored(db, tmp_path):
    trigger = _dtc_only_case(db, trigger_code="P3750", past_code="3750")
    missing = run_repair_history_search(db.path, trigger, now=NOW, oem_index_path=tmp_path / "nope.db")
    assert missing["oem_references"] == []
    bad = OemIndex(tmp_path / "bad.db")
    conn = sqlite3.connect(bad.path)
    conn.execute("PRAGMA user_version=2")
    conn.close()
    assert open_oem_index(bad.path) is None
    out = run_repair_history_search(db.path, trigger, now=NOW, oem_index_path=bad.path)
    assert _by_description(out)["Replace solenoid"]["similarity_score"] == 0.0


# ---------------------------------------------------------------- DTC identity


def test_numeric_and_display_code_of_one_package_fault_match(db, oem):
    oem.package("acme-trans")
    oem.dtc("acme-trans", "P3750", "3750", description="Synthetic fault A")
    trigger = _dtc_only_case(db, trigger_code="P3750", past_code="3750", past_protocol="J1939")
    out = run(db, trigger, oem)
    assert _by_description(out)["Replace solenoid"]["similarity_score"] == 1.0


def test_code_mapped_to_two_different_faults_is_left_alone(db, oem):
    oem.package("acme-trans")
    oem.package("other-engine")
    oem.dtc("acme-trans", "P4100", "4100")
    oem.dtc("other-engine", "U4100", "4100")
    trigger = _dtc_only_case(db, trigger_code="P4100", past_code="4100")
    out = run(db, trigger, oem)
    # P4100 is unambiguous, but 4100 names two faults: it keeps (code, protocol) and does not match.
    assert _by_description(out)["Replace solenoid"]["similarity_score"] == 0.0


def test_same_display_code_in_two_packages_is_one_fault(db, oem):
    oem.package("acme-trans")
    oem.package("acme-trans-hd")
    oem.dtc("acme-trans", "P0700", "700")
    oem.dtc("acme-trans-hd", "P0700", None)
    trigger = _dtc_only_case(db, trigger_code="p0700 ", past_code="P0700", trigger_protocol="OBD2",
                             past_protocol="UDS")
    assert _by_description(run(db, trigger, oem))["Replace solenoid"]["similarity_score"] == 1.0


def test_inactive_package_version_is_not_used(db, oem):
    oem.package("acme-trans", "1.0.0", active=False)
    oem.package("acme-trans", "2.0.0")
    oem.dtc("acme-trans", "P3750", "3750", version="1.0.0")
    trigger = _dtc_only_case(db, trigger_code="P3750", past_code="3750")
    assert _by_description(run(db, trigger, oem))["Replace solenoid"]["similarity_score"] == 0.0


def test_j1939_spn_fmi_match_whatever_the_code_text(db):
    trigger = _dtc_only_case(db, trigger_code="SPN 100 FMI 1", past_code="100-1", trigger_protocol="J1939",
                             past_protocol="J1939", trigger_spn=100, trigger_fmi=1, past_spn=100, past_fmi=1)
    assert _by_description(run(db, trigger))["Replace solenoid"]["similarity_score"] == 1.0


def test_j1939_different_fmi_does_not_match(db):
    trigger = _dtc_only_case(db, trigger_code="100-1", past_code="100-1", trigger_protocol="J1939",
                             past_protocol="J1939", trigger_spn=100, trigger_fmi=1, past_spn=100, past_fmi=4)
    assert _by_description(run(db, trigger))["Replace solenoid"]["similarity_score"] == 0.0


def test_spn_fmi_outside_j1939_is_not_a_standard_identity(db):
    trigger = _dtc_only_case(db, trigger_code="A1", past_code="B2", trigger_spn=100, trigger_fmi=1,
                             past_spn=100, past_fmi=1)
    assert _by_description(run(db, trigger))["Replace solenoid"]["similarity_score"] == 0.0


def test_package_spn_fmi_bridges_an_oem_code_to_a_j1939_readout(db, oem):
    oem.package("acme-engine")
    oem.dtc("acme-engine", "E-17", "17", spn=110, fmi=0)
    trigger = _dtc_only_case(db, trigger_code="E-17", past_code="110/0", past_protocol="J1939",
                             past_spn=110, past_fmi=0)
    assert _by_description(run(db, trigger, oem))["Replace solenoid"]["similarity_score"] == 1.0


def test_identity_resolver_without_index_keeps_plain_keys():
    identity = DtcIdentity(None)
    d = RecordedDtc(" P3750 ", "Manufacturer")
    identity.prime([d])
    assert identity.key(d) == ("p3750", "manufacturer")


# ---------------------------------------------------------------- references


def test_references_cite_package_and_mark_missing_descriptions(db, oem):
    oem.package("acme-trans")
    oem.dtc("acme-trans", "P3750", "3750", description="Synthetic fault A", system="Transmission")
    oem.dtc("acme-trans", "P3751", "3751")
    m = make_models(db.seed)
    trigger, _ = open_trigger(db.seed, m["m1"], dtc_codes=("P3750", "3751", "Z9999"))
    # Codes come back in recorded order (observed_at, then id); these share a time, so compare by code.
    refs = sorted(run(db, trigger, oem)["oem_references"], key=lambda r: r["display_code"])
    assert [r["display_code"] for r in refs] == ["P3750", "P3751"]
    first, second = refs
    assert first == {
        "code": "P3750", "protocol": "J1939", "package_id": "acme-trans", "version": "1.0.0",
        "display_code": "P3750", "numeric_code": "3750", "has_description": True,
        "description": "Synthetic fault A", "system": "Transmission", "source": "synthetic",
    }
    assert second["code"] == "3751"  # found by numeric code, reported with what was recorded
    assert second["has_description"] is False
    assert second["description_note"] == NO_DESCRIPTION
    assert "description" not in second


def test_references_put_the_units_make_first(db, oem):
    oem.package("acme-trans")
    oem.package("tug-trans")
    oem.dtc("acme-trans", "P0700")
    oem.dtc("tug-trans", "P0700")
    m = make_models(db.seed)  # trigger model is make "TUG"
    trigger, _ = open_trigger(db.seed, m["m1"], dtc_codes=("P0700",))
    refs = run(db, trigger, oem)["oem_references"]
    assert [r["package_id"] for r in refs] == ["tug-trans", "acme-trans"]


def test_references_fall_back_to_j1939_spn_fmi(db, oem):
    oem.package("acme-engine")
    oem.dtc("acme-engine", "E-17", "17", spn=110, fmi=0, description="Synthetic coolant fault")
    m = make_models(db.seed)
    trigger, _ = open_trigger(db.seed, m["m1"])
    db.seed.dtc(trigger, "110-0", "J1939", spn=110, fmi=0)
    refs = run(db, trigger, oem)["oem_references"]
    assert [(r["code"], r["display_code"], r["spn"], r["fmi"]) for r in refs] == [("110-0", "E-17", 110, 0)]


def test_references_are_capped(db, oem):
    for i in range(MAX_REFERENCES_PER_CODE + 2):
        oem.package(f"pkg-{i}")
        for code in range(10):
            oem.dtc(f"pkg-{i}", f"P10{code:02d}")
    m = make_models(db.seed)
    trigger, _ = open_trigger(db.seed, m["m1"], dtc_codes=tuple(f"P10{c:02d}" for c in range(10)))
    refs = run(db, trigger, oem)["oem_references"]
    assert len(refs) == MAX_REFERENCES
    per_code: dict[str, int] = {}
    for r in refs:
        per_code[r["code"]] = per_code.get(r["code"], 0) + 1
    assert max(per_code.values()) == MAX_REFERENCES_PER_CODE
