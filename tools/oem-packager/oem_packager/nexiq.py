"""Pure mapping from NEXIQ parser string pools to OEM package records.

Nothing in this module imports the NEXIQ parser or touches ``Reference/``. Inputs are plain lists of
strings (``parser.strings[i]['value']``), so the mapping is unit-testable with synthetic fixtures.

What the NEXIQ data gives (verified against Allison_Gen_3.BIN/.EN and Allison_Gen_4*.BIN/.EN):

* **DTC codes** as bare ``P/B/C/U####`` string tokens (BIN for Gen 3, EN tables for Gen 3 and Gen 4).
* **DTC descriptions** only as *adjacent* UTF-16 strings in the EN file. A description sits next to its
  code (before it, or between two copies of the code). EN labels are often cut short, so any candidate that
  is a strict prefix of a longer string in the file is rejected. Every description carries a confidence flag. Nothing is guessed: a code whose adjacent text is missing or contradictory
  gets ``description = None``.
* **PID / data-point tokens** ``PID_<hex>_<NAME>`` (Gen 4) and ``DP_<hex>_<Name>`` (Gen 3), each followed
  by printf-style format strings. Gen 3 sometimes adds numeric pairs that read as ``max, max, min, min``
  (for example ``8191.875`` / ``0`` for a 16-bit gear ratio). These are kept only as a *range hint* in the
  source text. Units, scale and offset are not in the data, so they stay null (AGENTS.md rule 5).
"""

from __future__ import annotations

import bisect
import hashlib
import re
from collections import Counter
from dataclasses import dataclass
from typing import Sequence

from . import model

DTC_RE = re.compile(r"^[PBCU][0-9]{4}$")
PID_TOKEN_RE = re.compile(r"^(?:PID|DP)_([0-9A-Fa-f]{4})_(.+)$")
PID_PREFIXES = ("PID_", "DP_")
NUMBER_RE = re.compile(r"^-?[0-9]+(?:\.[0-9]+)?$")
FORMAT_RE = re.compile(r"^%")

# UI labels that sit next to codes in the EN tables but are not descriptions.
UI_LABELS = frozenset({"status", "dtc group", "group", "frame number", "frame  number", "freeze frame data"})
UI_LABEL_PREFIXES = ("diagnostic codes", "freeze frame", "transmission data list", "frame ")
# Only strings this close to a code are considered as its description.
DESCRIPTION_WINDOW = 2
# Upper bound for scanning toward the next DTC token; keeps the scan cheap on large string pools.
_MAX_SCAN = 40

CONF_CORROBORATED = "corroborated"  # same text found next to the code in >= 2 places
CONF_SINGLE = "single"  # found next to the code once
CONF_CONFLICTING = "conflicting"  # different texts next to the code; description left null
CONF_NONE = "none"  # no description text found; description left null


@dataclass(frozen=True)
class DtcFinding:
    """One DTC display code with the best description evidence found for it."""

    display_code: str
    description: str | None
    confidence: str
    occurrences: int
    in_code_pool: bool  # code appeared as a bare token in the code pool (BIN) rather than only in EN text
    evidence: str  # short human-readable provenance, e.g. "EN string #1204"
    alternates: tuple[str, ...] = ()  # conflicting candidate texts (only when confidence == conflicting)


@dataclass(frozen=True)
class PidFinding:
    """One data-point token (``PID_``/``DP_``) with declared fields that the data actually gives."""

    token: str
    pid_hex: str
    name: str
    formats: tuple[str, ...]
    range_max: float | None
    range_min: float | None


def safe_id(raw: str) -> str:
    """Deterministic id that passes the loader's id rule (ADR-015; PackagePathRules.IsSafeId).

    A token that is already a valid id is kept as lowercase (so ids stay stable). Anything else is cleaned and
    suffixed with a SHA-1 of the raw token, so two different tokens can never collide. The raw token is kept in
    the record's ``source`` text.
    """
    lowered = raw.lower()
    if model.ID_RE.match(lowered) and not lowered.endswith("."):
        return lowered
    cleaned = re.sub(r"[^a-z0-9._-]+", "_", lowered).strip("_.-")[:55] or "id"
    digest = hashlib.sha1(raw.encode("utf-8")).hexdigest()[:8]
    return f"{cleaned}_{digest}"


def unique_in_order(items):
    seen = set()
    out = []
    for item in items:
        if item not in seen:
            seen.add(item)
            out.append(item)
    return out


def dtc_tokens(strings: Sequence[str]) -> list[str]:
    """Bare DTC code tokens, unique, in pool order."""
    return unique_in_order(s for s in strings if DTC_RE.match(s))


def _is_description_candidate(text: str) -> bool:
    if len(text) < 8 or text != text.strip():
        return False
    if not (text[0].isupper() or text[0].isdigit()):
        return False  # EN parser sometimes drops a leading character (e.g. "ransmission ...")
    if "%" in text or "_" in text or text.startswith("Image="):
        return False
    if len(text.split()) < 2 or not any(ch.isalpha() for ch in text):
        return False
    if DTC_RE.match(text) or text.startswith(PID_PREFIXES):
        return False
    lowered = text.lower()
    if lowered in UI_LABELS or lowered.startswith(UI_LABEL_PREFIXES):
        return False
    return True


class _PrefixIndex:
    """Sorted index over all strings in the pool, for 'is this a truncated label' checks."""

    def __init__(self, strings: Sequence[str]):
        self._sorted = sorted(set(strings))

    def has_longer_extension(self, text: str) -> bool:
        i = bisect.bisect_left(self._sorted, text)
        while i < len(self._sorted) and self._sorted[i].startswith(text):
            if len(self._sorted[i]) > len(text):
                return True
            i += 1
        return False


def _best_description_near(strings: Sequence[str], idx: int, code_at: dict[int, str], index: _PrefixIndex):
    """Description for the code at ``idx``, or None. Returns (text, position).

    Two layouts occur in the EN tables:

    * Gen 3: the description sits *before* its code (``... Circuit Low Voltage, P0122``).
    * Gen 4: the code is repeated around its description (``C1312, Retarder ..., C1312``).

    The text before a code is preferred. Text after a code is only accepted when the next DTC token is the
    same code. The scan on each side stops at the next DTC token, so a neighbour's text is never used.
    """
    before: list[tuple[int, str, int]] = []
    after: list[tuple[int, str, int]] = []
    code = code_at[idx]
    for step, bucket in ((-1, before), (1, after)):
        pos = idx
        stop_code = None
        distance = 0
        # Scan up to the next DTC token (bounded), but only texts within the window are candidates.
        while distance < _MAX_SCAN:
            distance += 1
            pos += step
            if pos < 0 or pos >= len(strings):
                break
            if pos in code_at:
                stop_code = code_at[pos]
                break
            text = strings[pos]
            if distance <= DESCRIPTION_WINDOW and _is_description_candidate(text) and not index.has_longer_extension(text):
                bucket.append((distance, text, pos))
        if bucket is after and stop_code is not None and stop_code != code:
            after.clear()  # the following text belongs to another code

    for bucket in (before, after):
        texts = {t for _, t, _ in bucket}
        # A candidate that is a strict prefix of another candidate in the same window is a truncation.
        survivors = [c for c in bucket if not any(t != c[1] and t.startswith(c[1]) for t in texts)]
        if survivors:
            survivors.sort(key=lambda c: c[0])
            _, text, pos = survivors[0]
            return text, pos
    return None

def extract_dtc_findings(text_strings: Sequence[str], code_strings: Sequence[str] = ()) -> list[DtcFinding]:
    """Map DTC codes to descriptions.

    ``code_strings`` (e.g. BIN pool) and ``text_strings`` (e.g. EN pool) together define the set of codes;
    descriptions are only looked up in ``text_strings`` next to each code occurrence.
    """
    codes = unique_in_order([*dtc_tokens(code_strings), *dtc_tokens(text_strings)])
    code_set = set(codes)
    in_code_pool = set(dtc_tokens(code_strings))
    code_at = {i: s for i, s in enumerate(text_strings) if s in code_set}
    index = _PrefixIndex(text_strings)

    findings = []
    for code in codes:
        positions = [i for i, s in enumerate(text_strings) if s == code]
        hits = []
        for pos in positions:
            found = _best_description_near(text_strings, pos, code_at, index)
            if found is not None:
                hits.append(found)  # (text, position)

        occurrences = len(positions)
        if not hits:
            findings.append(DtcFinding(code, None, CONF_NONE, occurrences, code in in_code_pool, "no adjacent description text"))
            continue

        counts = Counter(text for text, _ in hits)
        if len(counts) > 1:
            findings.append(DtcFinding(
                code, None, CONF_CONFLICTING, occurrences, code in in_code_pool,
                f"{len(hits)} adjacent texts disagree; left null",
                tuple(sorted(counts)),
            ))
            continue

        text, pos = hits[0]
        confidence = CONF_CORROBORATED if len(hits) >= 2 else CONF_SINGLE
        findings.append(DtcFinding(
            code, text, confidence, occurrences, code in in_code_pool,
            f"EN string #{pos} ({len(hits)} adjacent hit{'s' if len(hits) != 1 else ''})",
        ))
    return findings


def _numeric_hint(numbers: list[str]) -> tuple[float | None, float | None]:
    """Read ``a, a, b, b`` as (max=a, min=b). Anything else is not a hint."""
    if len(numbers) != 4:
        return None, None
    a1, a2, b1, b2 = (float(n) for n in numbers)
    if a1 != a2 or b1 != b2:
        return None, None
    return a1, b1


def extract_pid_findings(strings: Sequence[str]) -> list[PidFinding]:
    """Data-point tokens, unique by token, with format strings and numeric range hints."""
    findings: dict[str, PidFinding] = {}
    starts = [i for i, s in enumerate(strings) if s.startswith(PID_PREFIXES) and PID_TOKEN_RE.match(s)]
    for n, i in enumerate(starts):
        token = strings[i]
        match = PID_TOKEN_RE.match(token)
        if token in findings:
            continue
        end = starts[n + 1] if n + 1 < len(starts) else len(strings)
        window = strings[i + 1:min(end, i + 8)]
        formats = tuple(s for s in window[:2] if FORMAT_RE.match(s))
        numbers = [s for s in window if NUMBER_RE.match(s)][:4]
        range_max, range_min = _numeric_hint(numbers)
        findings[token] = PidFinding(
            token=token,
            pid_hex=match.group(1).upper(),
            name=match.group(2).replace("_", " "),
            formats=formats,
            range_max=range_max,
            range_min=range_min,
        )
    return list(findings.values())


# ---------------------------------------------------------------------------
# Mapping to ADR-015 JSON records (dict form, keys are the snake_case contract names).
# ---------------------------------------------------------------------------

def _format_num(value: float) -> str:
    return str(int(value)) if float(value).is_integer() else str(value)


def dtc_source_text(finding: DtcFinding, file_label: str) -> str:
    parts = [f"NEXIQ {file_label}: code {'in BIN code pool' if finding.in_code_pool else 'from EN text'}"]
    if finding.description is not None:
        parts.append(f"description confidence={finding.confidence} ({finding.occurrences} occurrence(s)); {finding.evidence}")
    else:
        parts.append(f"description {finding.confidence}: {finding.evidence}")
        if finding.alternates:
            parts.append("candidate texts: " + " / ".join(finding.alternates))
    parts.append("bare DTC string, no SPN/FMI in source")
    return "; ".join(parts)


def dtc_record(finding: DtcFinding, file_label: str, system: str | None = None) -> dict:
    return {
        "display_code": finding.display_code,
        "numeric_code": None,
        "description": finding.description,
        "system": system,
        "severity": None,
        "spn": None,
        "fmi": None,
        "protocol": None,
        "source": dtc_source_text(finding, file_label),
    }


def pid_record(finding: PidFinding, file_label: str) -> dict:
    hint = ""
    if finding.range_max is not None and finding.range_min is not None:
        hint = (f"; range hint max={_format_num(finding.range_max)} min={_format_num(finding.range_min)} "
                "(BIN numeric pair, order inferred, not a scale)")
    fmt = f"; format {', '.join(finding.formats)}" if finding.formats else ""
    return {
        "id": safe_id(finding.token),
        "name": finding.name,
        "description": None,
        "unit": None,
        "scaling_kind": "linear",
        "scale": None,
        "offset": None,
        "enum_values": [],
        "bits": [],
        "source": f"NEXIQ {file_label}: token {finding.token}{fmt}{hint}; units/scale not in data",
    }