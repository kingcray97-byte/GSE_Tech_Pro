"""Locate and import the NEXIQ reference parsers *by path*.

The parsers live in ``Reference/Heavy duty OEM/bin_parser`` (read-only, never bundled, never copied into
this repo). This module only imports them from wherever the caller points, so the existing parser is the
single implementation of BIN/EN decoding.
"""

from __future__ import annotations

import importlib.util
from pathlib import Path
from types import ModuleType

# tools/oem-packager/oem_packager/reference.py -> repo root is three levels above the package dir.
REPO_ROOT = Path(__file__).resolve().parents[3]
DEFAULT_REFERENCE_DIR = REPO_ROOT / "Reference" / "Heavy duty OEM"
VEHICLE_DATA_SUBDIR = Path("NEXIQ") / "eTechnician" / "VehicleData"


class ReferenceMissing(RuntimeError):
    """The reference parser directory or its modules are not present."""


def _load_by_path(module_name: str, path: Path) -> ModuleType:
    if not path.is_file():
        raise ReferenceMissing(f"parser module not found: {path}")
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise ReferenceMissing(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def load_nexiq_parsers(parser_dir: Path | None = None, reference_dir: Path | None = None):
    """Return ``(BinFileParser, EnFileParser)``.

    ``parser_dir`` is the folder that holds ``parser.py`` and ``en_parser.py``. When omitted it is
    ``<reference_dir>/bin_parser``; ``reference_dir`` defaults to the repo's ``Reference/Heavy duty OEM``.
    """
    ref = Path(reference_dir) if reference_dir else DEFAULT_REFERENCE_DIR
    pdir = Path(parser_dir) if parser_dir else ref / "bin_parser"
    bin_mod = _load_by_path("nexiq_bin_parser", pdir / "parser.py")
    en_mod = _load_by_path("nexiq_en_parser", pdir / "en_parser.py")
    return bin_mod.BinFileParser, en_mod.EnFileParser


def default_vehicle_data_dir(reference_dir: Path | None = None) -> Path:
    ref = Path(reference_dir) if reference_dir else DEFAULT_REFERENCE_DIR
    return ref / VEHICLE_DATA_SUBDIR