"""ADR-015 schema rules for OEM package content.

Developer-side mirror of the C# loader's checks (src/GseTechPro.Oem/OemPackageLoader.cs and
Internal/PackageSource.cs). Every error here is an error the tablet loader would also raise, and the
parity was checked by running ``OemPackageLoader.ValidateDetailed`` on the built package (see README).

Functions take already-parsed JSON objects and return human-readable strings. Warnings never fail a build.
"""

from __future__ import annotations

from . import model

SAFE_TOP_LEVEL = frozenset((model.MANIFEST_NAME, *model.TOP_LEVEL_JSON))


def _is_int(value) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _is_str_list(value) -> bool:
    return isinstance(value, list) and all(isinstance(v, str) for v in value)


def _semver_tuple(text):
    if not isinstance(text, str) or not model.SEMVER_RE.match(text):
        return None
    return tuple(int(p) for p in text.split("."))


def id_problem(value, *, manifest: bool = False) -> str | None:
    """Why an id is not allowed (C# IsSafeId + Validate), or None when it is fine."""
    if not isinstance(value, str):
        return "id is missing"
    if manifest:
        if not model.PACKAGE_ID_RE.match(value) or value.endswith("."):
            return "must be 1-64 lowercase letters, digits, '.', '_' or '-' and start with a letter or digit"
    else:
        if not model.ID_RE.match(value) or value.endswith("."):
            return "is empty or contains unsupported characters (allowed: letters, digits, '.', '_', '-'; 1-64 chars)"
    if value.split(".", 1)[0].upper() in model.RESERVED_DEVICE_NAMES:
        return "uses a reserved device name"
    return None


def _addr_ok(value, limit) -> bool:
    return value is None or (_is_int(value) and 0 <= value <= limit)


def _engine_contains(lo, hi) -> bool:
    return lo <= model.ENGINE_API_CHECK <= hi


def validate_manifest(manifest) -> tuple[list[str], list[str]]:
    errors: list[str] = []
    warnings: list[str] = []
    if not isinstance(manifest, dict):
        return ["manifest.json must be a JSON object"], warnings

    known = {
        "format_version", "id", "name", "version", "engine_api_min", "engine_api_max", "tier", "match",
        "priority", "capabilities", "files", "source", "coverage_note",
    }
    for key in manifest:
        if key not in known:
            warnings.append(f"manifest: unknown key '{key}' (ignored by the loader)")

    if manifest.get("format_version") != model.SCHEMA_FORMAT_VERSION:
        errors.append(f"manifest: format_version must be {model.SCHEMA_FORMAT_VERSION}")

    problem = id_problem(manifest.get("id"), manifest=True)
    if problem:
        errors.append(f"manifest.json: id '{manifest.get('id')}' {problem}")

    name = manifest.get("name")
    if not isinstance(name, str) or not name.strip():
        errors.append("manifest: name is required")

    if _semver_tuple(manifest.get("version")) is None:
        errors.append(f"manifest: version '{manifest.get('version')}' is not SemVer major.minor.patch")

    lo = _semver_tuple(manifest.get("engine_api_min"))
    hi = _semver_tuple(manifest.get("engine_api_max"))
    if lo is None or hi is None:
        errors.append("manifest: engine_api_min and engine_api_max must be SemVer")
    elif lo > hi:
        errors.append("manifest: engine_api_min is greater than engine_api_max")
    elif not _engine_contains(lo, hi):
        errors.append(
            f"manifest: package needs engine API {manifest.get('engine_api_min')}..{manifest.get('engine_api_max')} "
            f"but this engine is {'.'.join(map(str, model.ENGINE_API_CHECK))}")

    tier = manifest.get("tier")
    if not _is_int(tier) or tier not in model.TIERS:
        errors.append(f"manifest: tier must be an integer 0-3, got {tier!r}")

    if not _is_int(manifest.get("priority")):
        errors.append("manifest: priority must be an integer")

    match = manifest.get("match")
    if not isinstance(match, dict):
        errors.append("manifest: match must be an object")
    else:
        for key in ("makes", "regions", "protocols", "ecu_ids"):
            if not isinstance(match.get(key, []), list):
                errors.append(f"manifest: match.{key} must be a list")
        makes = match.get("makes", [])
        if not _is_str_list(makes) or any(not m.strip() for m in makes):
            errors.append("manifest: match.makes must not contain empty values")
        for region in match.get("regions", []):
            if region not in model.REGIONS:
                errors.append(f"manifest: match.regions has unknown region '{region}'")
        for proto in match.get("protocols", []):
            if proto not in model.PROTOCOLS:
                errors.append(f"manifest: match.protocols has unknown protocol '{proto}'")
        ymin, ymax = match.get("year_min"), match.get("year_max")
        for label, value in (("year_min", ymin), ("year_max", ymax)):
            if value is not None and not _is_int(value):
                errors.append(f"manifest: match.{label} must be an integer or null")
        if _is_int(ymin) and _is_int(ymax) and ymin > ymax:
            errors.append(f"manifest: match year_min {ymin} is greater than year_max {ymax}")
        if not makes and not match.get("regions") and ymin is None and ymax is None:
            warnings.append("manifest: match rules are empty, so this package applies to every vehicle")

    caps = manifest.get("capabilities", [])
    if not _is_str_list(caps):
        errors.append("manifest.json: capabilities must be a list of strings")
    else:
        for cap in caps:
            if not model.CAPABILITY_RE.match(cap):
                errors.append(f"manifest.json: capability '{cap}' must be lowercase letters, digits, '_', '.' or '-'")
            elif cap not in model.KNOWN_CAPABILITIES:
                errors.append(f"manifest: unknown capability '{cap}'")
        if len(set(caps)) != len(caps):
            errors.append("manifest: duplicate capability")

    files = manifest.get("files", [])
    if not isinstance(files, list):
        errors.append("manifest: files must be a list")
    else:
        seen = set()
        for entry in files:
            if not isinstance(entry, dict):
                errors.append("manifest: files entries must be objects")
                continue
            path = entry.get("path")
            if not isinstance(path, str) or path in seen:
                errors.append(f"manifest: duplicate or invalid files path {path!r}")
            seen.add(path)
            if not isinstance(entry.get("sha256"), str) or not model.SHA256_RE.match(entry.get("sha256", "")):
                errors.append(f"manifest: files[{path}] sha256 must be 64 lowercase hex chars")
            if not _is_int(entry.get("size_bytes")) or entry.get("size_bytes", -1) < 0:
                errors.append(f"manifest: files[{path}] size_bytes must be a non-negative integer")

    for key in ("source", "coverage_note"):
        if manifest.get(key) is not None and not isinstance(manifest.get(key), str):
            errors.append(f"manifest: {key} must be a string or null")
    if not manifest.get("source"):
        warnings.append("manifest.json: source is not recorded (cite the manual/standard the data came from)")
    return errors, warnings


def validate_content(manifest: dict, content: dict) -> tuple[list[str], list[str]]:
    """Check the JSON files against the manifest. ``content`` maps file name -> parsed JSON
    (``procedures/<id>.json`` keys included). Missing optional files are treated as empty."""
    errors: list[str] = []
    warnings: list[str] = []
    ecus = content.get("ecus.json", [])
    dtcs = content.get("dtcs.json", [])
    pids = content.get("pids.json", [])
    services = content.get("services.json", [])
    vehicles = content.get("vehicles.json", [])
    procedures = {k: v for k, v in content.items() if k.startswith(model.PROCEDURE_DIR)}

    for label, value in (("ecus.json", ecus), ("dtcs.json", dtcs), ("pids.json", pids),
                         ("services.json", services), ("vehicles.json", vehicles)):
        if not isinstance(value, list):
            errors.append(f"{label} must be a JSON array")
    if errors:
        return errors, warnings

    # ECUs ------------------------------------------------------------------
    ecu_ids: set[str] = set()
    addressed_ecus = 0
    for ecu in ecus:
        eid = ecu.get("id")
        problem = id_problem(eid)
        if problem:
            errors.append(f"ecus.json: ECU id '{eid}' {problem}")
        elif eid in ecu_ids:
            errors.append(f"ecus.json: duplicate ECU id '{eid}'")
        if isinstance(eid, str):
            ecu_ids.add(eid)
        if ecu.get("name") is not None and not isinstance(ecu.get("name"), str):
            errors.append(f"ecus.json: ECU '{eid}' name must be a string or null")
        if not _addr_ok(ecu.get("request_id"), 0x1FFFFFFF) or not _addr_ok(ecu.get("response_id"), 0x1FFFFFFF):
            errors.append(f"ecus.json: ECU '{eid}' CAN ids must be 0..0x1FFFFFFF or null")
        if not _addr_ok(ecu.get("target_address"), 0xFF) or not _addr_ok(ecu.get("source_address"), 0xFF):
            errors.append(f"ecus.json: ECU '{eid}' J1939 addresses must be 0..255 or null")
        if "is_extended" in ecu and not isinstance(ecu["is_extended"], bool):
            errors.append(f"ecus.json: ECU '{eid}' is_extended must be a boolean")
        for proto in ecu.get("protocols", []) or []:
            if proto not in model.PROTOCOLS:
                errors.append(f"ecus.json: ECU '{eid}' unknown protocol '{proto}'")
        if ecu.get("request_id") is not None:
            addressed_ecus += 1

    # DTCs: keyed by display code, case-insensitively (C# OrdinalIgnoreCase) ----
    seen_codes: set[str] = set()
    for dtc in dtcs:
        code = dtc.get("display_code")
        if (not isinstance(code, str) or not code.strip() or len(code) > model.MAX_DTC_CODE_LENGTH
                or code != code.strip() or any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in code)):
            errors.append(f"dtcs.json: display code {code!r} is empty, too long, or has control/edge whitespace")
            continue
        key = code.upper()
        if key in seen_codes:
            errors.append(f"dtcs.json: duplicate DTC display code '{code}' (codes are keyed by package + display code)")
        seen_codes.add(key)
        for key_name in ("description", "numeric_code", "system", "severity", "source"):
            if dtc.get(key_name) is not None and not isinstance(dtc.get(key_name), str):
                errors.append(f"dtcs.json: {code}.{key_name} must be a string or null")
        spn, fmi = dtc.get("spn"), dtc.get("fmi")
        if spn is not None and (not _is_int(spn) or not 0 <= spn <= 524287):
            errors.append(f"dtcs.json: {code} spn out of range")
        if fmi is not None and (not _is_int(fmi) or not 0 <= fmi <= 31):
            errors.append(f"dtcs.json: {code} fmi out of range")
        if dtc.get("protocol") is not None and dtc.get("protocol") not in model.PROTOCOLS:
            errors.append(f"dtcs.json: {code} unknown protocol '{dtc.get('protocol')}'")

    # PIDs ------------------------------------------------------------------
    pid_ids: set[str] = set()
    units_present = 0
    for pid in pids:
        pid_id = pid.get("id")
        problem = id_problem(pid_id)
        if problem:
            errors.append(f"pids.json: PID id '{pid_id}' {problem}")
        elif pid_id in pid_ids:
            errors.append(f"pids.json: duplicate PID id '{pid_id}'")
        if isinstance(pid_id, str):
            pid_ids.add(pid_id)
        kind = pid.get("scaling_kind", "linear")
        if kind not in model.PID_SCALING_KINDS:
            errors.append(f"pids.json: PID '{pid_id}' has unknown scaling kind '{kind}'")
        if kind == "enumeration" and not pid.get("enum_values"):
            errors.append(f"pids.json: PID '{pid_id}' enumeration needs enum_values")
        if kind == "bitfield" and not pid.get("bits"):
            errors.append(f"pids.json: PID '{pid_id}' bitfield needs bits")
        for bit in pid.get("bits", []) or []:
            index = bit.get("bit")
            if not _is_int(index) or not 0 <= index <= 63:
                errors.append(f"pids.json: PID '{pid_id}' bit index {index} is out of range (0-63)")
        for key in ("scale", "offset"):
            value = pid.get(key)
            if value is not None and (isinstance(value, bool) or not isinstance(value, (int, float))):
                errors.append(f"pids.json: PID '{pid_id}' {key} must be a number or null")
        if pid.get("unit"):
            units_present += 1

    # Services (read-only default, state-changing gate, ADR-015 section 5) ----
    capabilities = set(manifest.get("capabilities", []) or [])
    service_ids: set[str] = set()
    for svc in services:
        sid_id = svc.get("id")
        problem = id_problem(sid_id)
        if problem:
            errors.append(f"services.json: service template id '{sid_id}' {problem}")
        elif sid_id in service_ids:
            errors.append(f"services.json: duplicate service template id '{sid_id}'")
        if isinstance(sid_id, str):
            service_ids.add(sid_id)
        for param in svc.get("parameters", []) or []:
            if param.get("type") not in model.PARAMETER_TYPES:
                errors.append(f"services.json: '{sid_id}' parameter '{param.get('name')}' has unknown type '{param.get('type')}'")
            elif param.get("type") == "enum" and not param.get("choices"):
                errors.append(f"services.json: '{sid_id}' enum parameter '{param.get('name')}' has no choices")
        service_id = svc.get("service_id", "")
        if not isinstance(service_id, str) or not model.SERVICE_ID_RE.match(service_id):
            errors.append(f"services.json: '{sid_id}' uses unknown service id '{service_id}' (expected 'uds.0xNN' from the engine whitelist)")
            continue
        changing = svc.get("is_state_changing")
        if not isinstance(changing, bool):
            errors.append(f"services.json: '{sid_id}' is_state_changing must be a boolean")
            continue
        refs = svc.get("safety_warning_refs", []) or []
        if not _is_str_list(refs) or any(not r.strip() for r in refs):
            errors.append(f"services.json: '{sid_id}' safety_warning_refs must be non-empty strings")
        if service_id.startswith("uds.0x"):
            sid = int(service_id[len("uds.0x"):], 16)
            if sid in model.STATE_CHANGING_UDS_SIDS and not changing:
                errors.append(f"services.json: '{sid_id}' uses state-changing service 0x{sid:02X} but is not marked is_state_changing")
            if sid not in model.STATE_CHANGING_UDS_SIDS and sid not in model.READ_ONLY_UDS_SIDS:
                errors.append(f"services.json: '{sid_id}' uses service 0x{sid:02X}, which is not in the engine whitelist")
        if changing:
            cap = svc.get("required_capability")
            if not cap:
                errors.append(f"services.json: '{sid_id}' is state-changing and must name a required_capability")
            elif cap not in capabilities:
                errors.append(f"services.json: '{sid_id}' requires capability '{cap}', which the manifest does not declare")
            if not refs:
                errors.append(f"services.json: '{sid_id}' is state-changing and must carry at least one safety_warning_refs entry")

    # Vehicles and match references -----------------------------------------
    for index, veh in enumerate(vehicles):
        if not veh.get("make") or not veh.get("model"):
            errors.append(f"vehicles.json: entry {index} needs a make and a model")
        if veh.get("region") not in model.REGIONS:
            errors.append(f"vehicles.json: entry {index} has unknown region '{veh.get('region')}'")
        for ref in veh.get("ecu_ids", []) or []:
            if ref not in ecu_ids:
                errors.append(f"vehicles.json: entry {index} ({veh.get('make')} {veh.get('model')}) references unknown ECU id '{ref}'")
    match = manifest.get("match", {}) if isinstance(manifest.get("match"), dict) else {}
    for ref in match.get("ecu_ids", []) or []:
        if ref not in ecu_ids:
            errors.append(f"manifest: match.ecu_ids references unknown ECU '{ref}'")

    # Procedures ------------------------------------------------------------
    for path, proc in procedures.items():
        stem = path[len(model.PROCEDURE_DIR):-len(".json")]
        if not isinstance(proc, dict) or proc.get("id") != stem:
            errors.append(f"{path}: procedure id must match the file name '{stem}'")
            continue
        problem = id_problem(proc.get("id"))
        if problem:
            errors.append(f"{path}: procedure id '{proc.get('id')}' {problem}")
        if not isinstance(proc.get("name"), str) or not proc.get("name", "").strip():
            errors.append(f"{path}: procedure has no name")
        if not _is_str_list(proc.get("steps", [])):
            errors.append(f"{path}: steps must be strings")
        if not _is_str_list(proc.get("safety_warning_refs", []) or []):
            errors.append(f"{path}: safety_warning_refs must be strings")
        elif not proc.get("safety_warning_refs"):
            warnings.append(f"{path}: procedure has no safety_warning_refs")

    # Tier claims must match the content (ADR-015 section 4) -----------------
    tier = manifest.get("tier")
    if _is_int(tier):
        if tier >= 1 and units_present == 0:
            errors.append("manifest: tier >= 1 claims PID names/units but no PID has a unit")
        if tier >= 2 and addressed_ecus == 0:
            errors.append("manifest: tier >= 2 claims addressing but no ECU has a request_id")
        if tier >= 3 and not procedures and not services:
            errors.append("manifest: tier 3 claims procedures/service templates but none are present")
        if tier == 0 and units_present:
            warnings.append(f"manifest: tier 0 but {units_present} PID(s) have units (tier 1 would be justified)")
    return errors, warnings