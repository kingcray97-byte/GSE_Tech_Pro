"""Constants that mirror ADR-015 and the Core contracts (src/GseTechPro.Core/Contracts/OemPackageContracts.cs).

Enum wire values are the lowercase *member names* that ``JsonStringEnumConverter(SnakeCaseLower)``
produces (``J1939`` -> ``j1939``, ``HeavyDuty`` -> ``heavy_duty``). Keep these in sync with the Core enums.
"""

from __future__ import annotations

import re

SCHEMA_FORMAT_VERSION = 1
# Format 2 (ADR-015 section 11) adds the optional automotive sections in EXTENDED_JSON. A package that carries
# any of them must declare format_version 2; a package without them stays format 1 (byte-identical output).
EXTENDED_FORMAT_VERSION = 2
FORMAT_VERSIONS = (1, 2)

# Engine-API range the generated packages are authored against (ADR-015 section 2). Widen when the
# compiled engine's API version moves; packages must not claim a range the engine does not implement.
ENGINE_API_MIN = "1.0.0"
ENGINE_API_MAX = "1.9.0"

# ProtocolType members (OrganizationEnums.cs) as lowercase wire names.
PROTOCOLS = ("j1939", "j1708", "obd2", "uds", "manufacturer")
# VehicleRegion members (VehicleEnums.cs) as lowercase wire names.
REGIONS = ("domestic", "asian", "european", "heavy_duty")
TIERS = (0, 1, 2, 3)

# NEXIQ BIN protocol token -> ProtocolType wire name (only tokens the enum can express).
NEXIQ_PROTOCOL_TOKENS = {"J1939": "j1939", "J1708": "j1708", "OBD2": "obd2", "UDS": "uds"}

# Capabilities a package may *request* (ADR-015 section 5). A package never grants itself engine features.
KNOWN_CAPABILITIES = (
    "read_dtc",
    "clear_dtc",
    "live_data",
    "read_data",
    "write_data",
    "actuator_test",
    "procedures",
    "ecu_coding",
    "reset_services",
)

# UDS service ids the engine classifies (UdsPolicy, ADR-015 section 5).
READ_ONLY_UDS_SIDS = frozenset({0x10, 0x3E, 0x19, 0x22})
STATE_CHANGING_UDS_SIDS = frozenset({0x14, 0x2E, 0x2F, 0x31, 0x11, 0x27})

# Engine-known service ids: UDS by SID, or a J1939/J1708/OBD2 read-only name.
SERVICE_ID_RE = re.compile(r"^(uds\.0x[0-9A-Fa-f]{2}|j1939\.[a-z0-9_]+|j1708\.[a-z0-9_]+|obd2\.[a-z0-9_]+)$")

# Id rules mirror PackagePathRules.IsSafeId / OemPackageLoader (src/GseTechPro.Oem). Keep in sync.
PACKAGE_ID_RE = re.compile(r"^[a-z0-9][a-z0-9._-]{0,63}$")  # manifest id: lowercase only
ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")  # ECU, PID, service, procedure ids
CAPABILITY_RE = re.compile(r"^[a-z][a-z0-9_.-]{0,63}$")
PARAMETER_TYPES = ("byte", "uint16", "uint32", "bytes", "enum", "string")
PID_SCALING_KINDS = ("linear", "enumeration", "bitfield", "string")
MAX_PATH_LENGTH = 240
MAX_DTC_CODE_LENGTH = 128
RESERVED_DEVICE_NAMES = frozenset({
    "CON", "PRN", "AUX", "NUL",
    *(f"COM{i}" for i in range(1, 10)),
    *(f"LPT{i}" for i in range(1, 10)),
})
# The engine API the C# loader checks against: CurrentEngineApiVersion = (HostProtocol.Version, MinorVersion, 0).
ENGINE_API_CHECK = (1, 1, 0)
SEMVER_RE = re.compile(r"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$")
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")

MANIFEST_NAME = "manifest.json"
# Top-level JSON files a package may contain (ADR-015 section 1).
TOP_LEVEL_JSON = ("ecus.json", "dtcs.json", "pids.json", "services.json", "vehicles.json")
PROCEDURE_DIR = "procedures/"
STRINGS_DIR = "strings/"
# Optional format-2 sections (ADR-015 section 11). Mirrors OemPackageLayout.ExtendedFiles.
EXTENDED_JSON = ("topology.json", "coding.json", "actuators.json", "resets.json", "signals.json")

# Allowed values in the format-2 sections. Mirrors OemExtendedContracts.cs (OemConfidence, OemNetworkKinds,
# OemCodingKinds, OemActuatorKinds, OemResetKinds). Keep in sync.
CONFIDENCE_VALUES = ("source", "derived", "observed", "unverified")
# OemByteOrders: signals.json signals and pids.json byte_order.
BYTE_ORDERS = ("little_endian", "big_endian")
NETWORK_KINDS = ("can", "can_fd", "lin", "k_line", "j1850", "j1708", "flexray", "most", "ethernet", "other")
CODING_KINDS = ("long_coding", "short_coding", "adaptation", "did_write")
ACTUATOR_METHODS = ("io_control", "routine")
ACTUATOR_CONTROL_OPTIONS = (
    "return_control_to_ecu", "reset_to_default", "freeze_current_state", "short_term_adjustment",
    "start_routine", "stop_routine", "request_results",
)
RESET_PURPOSES = ("ecu_reset", "service_interval", "adaptation_reset", "relearn", "battery_registration",
                  "regeneration", "calibration", "other")
RESET_METHODS = ("ecu_reset", "routine", "did_write", "procedure")
# Default capability each write-capable section asks for.
SECTION_CAPABILITY = {"coding.json": "ecu_coding", "actuators.json": "actuator_test", "resets.json": "reset_services"}

# OEM transport/protocol tokens seen in automotive extractions -> ProtocolType wire name. The raw token is
# kept in topology.json (network ``transport``) and in the record's ``source``; it is never put in a
# ProtocolType field, which the loader would refuse. Tokens are matched case-insensitively.
PROTOCOL_ALIASES = {
    "j1939": "j1939", "j1708": "j1708", "obd2": "obd2", "obdii": "obd2", "uds": "uds", "manufacturer": "manufacturer",
    "iso14229": "uds", "iso15765": "uds", "uds_can": "uds",
    "gm_uds_29": "uds", "ford_uds_can": "uds", "odis_uds_can": "uds", "vcp_uds_can": "uds",
    "gmlan": "manufacturer", "gmlan_11": "manufacturer", "class2": "manufacturer", "kwp2000": "manufacturer",
    "fiat": "manufacturer",
}
# Region aliases. "global" in an automotive extraction means every light-duty region; it never includes
# heavy_duty, so automotive packages stay out of the HD selector.
REGION_ALIASES = {"global": ("domestic", "asian", "european")}

# Developer-side files that may sit next to a source tree but never go into a package.
NON_PACKAGE_FILES = ("COVERAGE.md", "README.md", "import_report.json")

# Placeholder ECU for the transmission module (Allison slice).
TCM_ECU_ID = "TCM"
TCM_ECU_NAME = "Transmission control module"

TODO_SPEC = "TODO: needs spec from manual"