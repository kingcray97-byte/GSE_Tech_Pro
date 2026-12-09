"""Build, read and validate ``.gseoem`` packages (ADR-015 section 1).

* ``build_package`` turns a source tree into a deterministic zip: fixed entry timestamps, sorted entry
  names, fixed compression, and a ``manifest.json`` that lists the SHA-256 and size of every other file.
* ``read_package_entries`` opens a zip with the same refusals the tablet loader applies: no path
  traversal, no absolute or drive-qualified names, no symlinks, no unknown file types, bounded entry
  count and size, and a crude zip-bomb ratio check.
* ``validate_path`` accepts a ``.gseoem`` file or an unpacked directory and returns a report.
"""

from __future__ import annotations

import hashlib
import json
import os
import stat
import zipfile
from dataclasses import dataclass, field
from pathlib import Path

from . import model
from .validate import validate_content, validate_manifest

# Fixed timestamp for every zip entry so the same input always yields identical bytes.
ZIP_DATE_TIME = (1980, 1, 1, 0, 0, 0)
ZIP_FILE_MODE = (stat.S_IFREG | 0o644) << 16

MAX_ENTRIES = 5000  # same as the app loader (OemPackageLimits.MaxEntries); gm alone has ~2,950 entries
MAX_ENTRY_BYTES = 32 * 1024 * 1024  # the app loader allows 64 MiB; raised 2026-12-09 for per-make merges
MAX_TOTAL_BYTES = 64 * 1024 * 1024  # the app loader allows 256 MiB; raised 2026-12-09 for per-make merges
MAX_COMPRESSION_RATIO = 200
RATIO_CHECK_MIN_BYTES = 1024 * 1024


class PackageError(Exception):
    """Raised when a source tree or package cannot be built or read safely."""


@dataclass
class ValidationReport:
    path: str
    errors: list[str] = field(default_factory=list)
    warnings: list[str] = field(default_factory=list)
    counts: dict[str, int] = field(default_factory=dict)
    manifest: dict | None = None

    @property
    def ok(self) -> bool:
        return not self.errors


def json_bytes(obj) -> bytes:
    return (json.dumps(obj, indent=2, ensure_ascii=False) + "\n").encode("utf-8")


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def is_allowed_name(name: str) -> bool:
    """True for names the loader accepts in a package (the layout in ADR-015 section 1)."""
    if name == model.MANIFEST_NAME or name in model.TOP_LEVEL_JSON or name in model.EXTENDED_JSON:
        return True
    parts = name.split("/")
    if len(parts) == 2 and parts[0] == "procedures" and parts[1].endswith(".json"):
        return True
    if len(parts) == 2 and parts[0] == "strings" and parts[1].endswith((".json", ".txt")):
        return True
    return False


def name_problem(name: str) -> str | None:
    """Why a package entry name is unsafe, or None when it is a safe relative path.

    Mirrors PackagePathRules.Validate in the C# loader (drive markers, control/reserved characters, reserved
    device names, dot/space endings) plus the ADR-015 layout check.
    """
    if not name or "\\" in name or name.startswith("/") or ":" in name:
        return f"unsafe entry name '{name}'"
    if len(name) > model.MAX_PATH_LENGTH:
        return f"entry name '{name}' is too long"
    if any(ord(ch) < 0x20 or ch in '<>"|?*' for ch in name):
        return f"entry name '{name}' has an invalid character"
    if name.endswith("/"):
        return f"directory entry '{name}' is not allowed"
    parts = name.split("/")
    if any(p in ("", ".", "..") for p in parts):
        return f"unsafe entry name '{name}' (path traversal or empty segment)"
    for part in parts:
        if part.endswith((".", " ")):
            return f"entry name '{name}' has a segment ending in dot or space"
        stem = part.split(".", 1)[0].upper()
        if stem in model.RESERVED_DEVICE_NAMES:
            return f"entry name '{name}' uses a reserved device name"
    if not is_allowed_name(name):
        return f"entry '{name}' is not a known package file"
    return None


def collect_source_files(src: Path) -> tuple[dict[str, bytes], list[str]]:
    """Package files under ``src`` (excluding manifest and developer-only files), plus any problems."""
    if not src.is_dir():
        raise PackageError(f"source '{src}' is not a directory")
    problems: list[str] = []
    files: dict[str, bytes] = {}
    for path in sorted(src.rglob("*")):
        if path.is_dir():
            continue
        rel = path.relative_to(src).as_posix()
        if rel == model.MANIFEST_NAME or rel in model.NON_PACKAGE_FILES:
            continue
        if "/" not in rel and rel.endswith((".gseoem", ".tmp")):
            continue  # a previously built package sitting next to its source tree
        if path.is_symlink():
            problems.append(f"symlink '{rel}' is not allowed")
            continue
        problem = name_problem(rel)
        if problem:
            problems.append(problem)
            continue
        files[rel] = path.read_bytes()
    return files, problems


def _parse_json_files(files: dict[str, bytes]) -> tuple[dict, list[str]]:
    content: dict = {}
    errors: list[str] = []
    for name, data in files.items():
        if not name.endswith(".json"):
            continue
        try:
            content[name] = json.loads(data.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError) as exc:
            errors.append(f"{name}: invalid JSON ({exc})")
    return content, errors


def _ensure_list_defaults(content: dict) -> dict:
    """Missing optional list files are treated as empty by the validator."""
    out = dict(content)
    for name in model.TOP_LEVEL_JSON:
        out.setdefault(name, [])
    return out


def check_source(src: Path) -> tuple[dict, dict, list[str], list[str]]:
    """Validate a source tree. Returns (manifest, content, errors, warnings)."""
    manifest_path = src / model.MANIFEST_NAME
    if not manifest_path.is_file():
        raise PackageError(f"'{src}' has no {model.MANIFEST_NAME}")
    files, problems = collect_source_files(src)
    errors = list(problems)
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        return {}, {}, [f"manifest.json: invalid JSON ({exc})"], []
    content, json_errors = _parse_json_files(files)
    errors += json_errors
    m_errors, warnings = validate_manifest(manifest)
    c_errors, c_warnings = validate_content(manifest, _ensure_list_defaults(content))
    errors += m_errors + c_errors
    warnings += c_warnings
    if manifest.get("files"):
        warnings.append("source manifest already lists files; build will rewrite the file list")
    return manifest, content, errors, warnings


def build_package(src: Path, out: Path) -> dict:
    """Write a deterministic ``.gseoem`` from a source tree. Refuses invalid content."""
    manifest, content, errors, warnings = check_source(src)
    if errors:
        raise PackageError("source has errors:\n  " + "\n  ".join(errors))

    files, _ = collect_source_files(src)
    file_entries = [
        {"path": name, "sha256": sha256_hex(files[name]), "size_bytes": len(files[name])}
        for name in sorted(files)
    ]
    out_manifest = dict(manifest)
    out_manifest["files"] = file_entries
    m_errors, _ = validate_manifest(out_manifest)
    if m_errors:
        raise PackageError("manifest errors after hashing:\n  " + "\n  ".join(m_errors))

    entries = [(model.MANIFEST_NAME, json_bytes(out_manifest))] + [(n, files[n]) for n in sorted(files)]
    total = sum(len(data) for _name, data in entries)
    too_big = [name for name, data in entries if len(data) > MAX_ENTRY_BYTES]
    if too_big or total > MAX_TOTAL_BYTES:
        raise PackageError(f"package would exceed the loader size limits (entries over {MAX_ENTRY_BYTES} bytes: "
                           f"{too_big or 'none'}; total {total} bytes, limit {MAX_TOTAL_BYTES}); nothing was written")
    out.parent.mkdir(parents=True, exist_ok=True)
    tmp = out.with_suffix(out.suffix + ".tmp")
    with zipfile.ZipFile(tmp, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for name, data in entries:
            info = zipfile.ZipInfo(name, date_time=ZIP_DATE_TIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = ZIP_FILE_MODE
            zf.writestr(info, data)
    os.replace(tmp, out)
    return {
        "out": str(out),
        "bytes": out.stat().st_size,
        "entries": len(entries),
        "sha256": sha256_hex(out.read_bytes()),
        "warnings": warnings,
    }


def read_package_entries(path: Path) -> tuple[dict[str, bytes], list[str]]:
    """Read a ``.gseoem`` zip with the loader's safety checks. Returns (entries, problems)."""
    problems: list[str] = []
    try:
        zf = zipfile.ZipFile(path)
    except (zipfile.BadZipFile, OSError) as exc:
        return {}, [f"not a readable zip: {exc}"]
    entries: dict[str, bytes] = {}
    with zf:
        infos = zf.infolist()
        if len(infos) > MAX_ENTRIES:
            return {}, [f"too many entries ({len(infos)} > {MAX_ENTRIES})"]
        total = 0
        seen_lower: set[str] = set()
        for info in infos:
            problem = name_problem(info.filename)
            if problem:
                problems.append(problem)
                continue
            if stat.S_ISLNK((info.external_attr >> 16) & 0xFFFF):
                problems.append(f"symlink entry '{info.filename}' is not allowed")
                continue
            if info.filename.lower() in seen_lower:
                problems.append(f"duplicate entry '{info.filename}' (case-insensitive)")
                continue
            seen_lower.add(info.filename.lower())
            if info.file_size > MAX_ENTRY_BYTES:
                problems.append(f"entry '{info.filename}' is too large ({info.file_size} bytes)")
                continue
            if (info.file_size > RATIO_CHECK_MIN_BYTES and info.compress_size
                    and info.file_size / info.compress_size > MAX_COMPRESSION_RATIO):
                problems.append(f"entry '{info.filename}' has a suspicious compression ratio")
                continue
            total += info.file_size
            if total > MAX_TOTAL_BYTES:
                problems.append("package expands beyond the total size limit")
                break
            try:
                entries[info.filename] = zf.read(info)
            except (zipfile.BadZipFile, RuntimeError, NotImplementedError) as exc:
                problems.append(f"entry '{info.filename}' cannot be read: {exc}")
    return entries, problems


def read_dir_entries(path: Path) -> tuple[dict[str, bytes], list[str]]:
    """Same view as a zip for an unpacked directory (installed layout or a source tree)."""
    problems: list[str] = []
    entries: dict[str, bytes] = {}
    for item in sorted(path.rglob("*")):
        if item.is_dir():
            continue
        rel = item.relative_to(path).as_posix()
        if rel in model.NON_PACKAGE_FILES:
            continue
        if "/" not in rel and rel.endswith(".gseoem"):
            continue  # the built package that sits next to its source tree (build skips it too)
        problem = name_problem(rel)
        if problem:
            problems.append(problem)
            continue
        entries[rel] = item.read_bytes()
    return entries, problems


def validate_path(path: Path) -> ValidationReport:
    report = ValidationReport(path=str(path))
    if path.is_dir():
        entries, problems = read_dir_entries(path)
        is_zip = False
    elif path.is_file():
        entries, problems = read_package_entries(path)
        is_zip = True
    else:
        report.errors.append(f"'{path}' does not exist")
        return report
    report.errors.extend(problems)
    if not entries and problems:
        return report

    raw = entries.get(model.MANIFEST_NAME)
    if raw is None:
        report.errors.append("package has no manifest.json")
        return report
    try:
        manifest = json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        report.errors.append(f"manifest.json: invalid JSON ({exc})")
        return report
    report.manifest = manifest

    content, json_errors = _parse_json_files({k: v for k, v in entries.items() if k != model.MANIFEST_NAME})
    report.errors.extend(json_errors)
    m_errors, m_warn = validate_manifest(manifest)
    c_errors, c_warn = validate_content(manifest, _ensure_list_defaults(content))
    report.errors.extend(m_errors + c_errors)
    report.warnings.extend(m_warn + c_warn)

    listed = manifest.get("files") if isinstance(manifest.get("files"), list) else []
    package_files = {k: v for k, v in entries.items() if k != model.MANIFEST_NAME}
    if not listed:
        if is_zip:
            report.errors.append("package manifest lists no files (hashes required in a .gseoem)")
        else:
            report.warnings.append("manifest lists no file hashes (source tree, not a built package)")
    else:
        by_path = {f.get("path"): f for f in listed if isinstance(f, dict)}
        for name, data in package_files.items():
            entry = by_path.get(name)
            if entry is None:
                report.errors.append(f"file '{name}' is not listed in the manifest")
                continue
            if entry.get("size_bytes") != len(data):
                report.errors.append(f"size mismatch for '{name}'")
            if entry.get("sha256") != sha256_hex(data):
                report.errors.append(f"SHA-256 mismatch for '{name}'")
        for name in by_path:
            if name not in package_files:
                report.errors.append(f"manifest lists '{name}' but it is missing from the package")

    report.counts = {
        "ecus": len(content.get("ecus.json", []) or []),
        "dtcs": len(content.get("dtcs.json", []) or []),
        "pids": len(content.get("pids.json", []) or []),
        "services": len(content.get("services.json", []) or []),
        "vehicles": len(content.get("vehicles.json", []) or []),
        "procedures": len([k for k in content if k.startswith(model.PROCEDURE_DIR)]),
        "networks": len(content.get("topology.json", []) or []),
        "codings": len(content.get("coding.json", []) or []),
        "actuators": len(content.get("actuators.json", []) or []),
        "resets": len(content.get("resets.json", []) or []),
        "files": len(package_files),
    }
    return report