# GSE Tech Pro — IT Deployment Guide

This guide covers installing, upgrading, and managing GSE Tech Pro across multiple tablets in a shop environment.

## What Gets Installed

`GSE-Tech-Pro-Setup.exe` installs the following components:

| Component | Location | Purpose |
|-----------|----------|---------|
| **GSE Tech Pro App** (x64) | `C:\Program Files\GSE Tech Pro\` | Main WinUI 3 application |
| **Device Host** (x86) | `C:\Program Files\GSE Tech Pro\host32\` | 32-bit process for J2534/RP1210 vendor DLLs (the app looks only next to itself or in `host32\`) |
| **Hantek 6074BE scope SDK DLLs** (x64) | `C:\Program Files\GSE Tech Pro\` | `HTHardDll.dll`, `HTSoftDll.dll`, `HTDisplayDll.dll`, `MeasDll.dll` from the Hantek 6074BE SDK, shipped app-local so `Hantek6074BeDevice` finds them via `AppContext.BaseDirectory` |
| **Embedded Python** | `C:\Program Files\GSE Tech Pro\Python\` | Python 3.12.10 + every AI service package (no pip on the tablet) |
| **Python AI Service** | `C:\Program Files\GSE Tech Pro\AiService\` | Local FastAPI service (RAG, tools, voice, vision) |
| **llama.cpp runtime** | `C:\Program Files\GSE Tech Pro\llama.cpp\` | `llama-server.exe` (pinned CPU/AVX2 build, MIT). Started and stopped by the AI service on 127.0.0.1; no Windows service (ADR-012) |
| **AI Models (GGUF)** | `C:\Program Files\GSE Tech Pro\models\` | `lfm3-omni.gguf` (LFM3-Omni-2B Q4_K_M, ~1.1 GB) + `nomic-embed-text.gguf` (v1.5), from `Reference\models\` at build time |
| **AI service config** | `C:\Program Files\GSE Tech Pro\AiService\config\config.yaml` | Written by setup from `installer/ai-service-config.yaml` (bundled paths; cloud off; no keys) |
| **Default manuals, first-run config** | `C:\ProgramData\GSE Tech Pro\` | `Manuals\` (default library) and `first-run-config.json` (from `/CONFIG`), machine-wide |
| **OEM data packages (bundled)** | `C:\Program Files\GSE Tech Pro\oem-packages\` | The newest `.gseoem` of each package in `data\oem-packages` (20 heavy/medium-duty families, all tier 0: trouble codes and parameter names for reference). Component `oem_packages`, in the Full and Core types |
| **OEM package store** | `C:\ProgramData\GseTechPro\oem\` | Created by setup with Modify for Users (every technician account writes it). The app installs the bundled packages here on its next start; installed packages, roll-back versions and the search index live here. Uninstall keeps it |
| **Database** | `%LOCALAPPDATA%\GseTechPro\gse-tech-pro.db` | Per Windows user, created by the app on first start; setup never writes or deletes it |
### Runtime Dependencies

The installer bundles or installs these runtimes:

- **.NET 8 Desktop Runtime (x64)** — for the main app
- **.NET 8 Desktop Runtime (x86)** — required for the 32-bit device host (J2534/RP1210 DLLs are 32-bit)
- **Windows App SDK** — for WinUI 3 controls and Mica/notifications
- **Microsoft Visual C++ 2015–2022 runtime (x64)** — needed by `llama-server.exe` (llama.cpp's `ggml.dll` loads `MSVCP140.dll` / `VCRUNTIME140.dll`). Setup runs Microsoft's `vc_redist.x64.exe /install /quiet /norestart` whenever the llama.cpp component is installed. A newer runtime already on the tablet is left alone; if the redistributable asks for a restart, setup asks for one at the end. The current runtime DLLs (14.51.36247: `MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll`, Microsoft-signed) also ship **app-local** in `llama.cpp\` next to `llama-server.exe`, so the model starts even when the tablet's machine-wide runtime is old (2026-11-24: a 2016 `MSVCP140.dll` crashed every llama.cpp tool with `0xC0000005`, and a silent redist run without administrator rights did not replace it).

> **Note:** Vendor diagnostic *drivers* (TOPDON RLink X3, Nexiq USB-Link, Noregon DLA+, PicoScope, Hantek USB driver) must be installed separately by the shop — they are not bundled due to proprietary licensing. The exception is the Hantek 6074BE *SDK DLLs* (`HTHardDll.dll`, `HTSoftDll.dll`, `HTDisplayDll.dll`, `MeasDll.dll`), which are bundled app-local (see "What Gets Installed"). The Hantek USB driver itself (`Hantek6000B*.sys/inf/cat`) is still required and is NOT bundled; `ReportMissingDrivers()` reminds the user. **Caveat:** redistribution rights for the Hantek SDK are still unverified (Phase 6/8 open item). Bundling is at the owner's explicit request; if the license turns out to forbid redistribution, fall back to "shop installs the vendor SDK" and remove the four `[Files]` entries from `installer/GSE-Tech-Pro-Setup.iss`.

## System Requirements
| Requirement | Minimum | Recommended |
|-------------|---------|-------------|
| OS | Windows 11 (64-bit) | Windows 11 Pro |
| CPU | Intel Core i5 (8th gen or newer) | Intel Core i7 |
| RAM | 8 GB | 16 GB |
| Disk Space | 10 GB free | 20 GB free (with model + manuals) |
| Display | 1920×1080 touch | 1920×1080 touch |

## Installation Methods

### Interactive Install (Single Tablet)

1. Copy `GSE-Tech-Pro-Setup.exe` to the tablet (USB or network share).
2. Double-click and follow the wizard.
3. Choose **Full installation** for app + AI service + llama.cpp + models, or **Core only** if using a shop AI server.
4. After install, the first-run setup wizard launches automatically.

### Silent Install (Multi-Tablet Deployment)

For deploying to many tablets via USB or Intune:

```bash
GSE-Tech-Pro-Setup.exe /SILENT /CONFIG="C:\path\to\config.ini"
```

Create a config file from `installer/config-template.ini` with shop-specific values (shop name, technicians, devices). Setup writes them to `C:\ProgramData\GSE Tech Pro\first-run-config.json`. If the `/CONFIG` file does not exist, setup stops instead of installing with defaults. `install_local_model = false` skips the llama.cpp runtime and models.

Useful extra switches: `/VERYSILENT /SUPPRESSMSGBOXES` (no windows at all), `/LOG="C:\path\setup.log"`, and `/COMPONENTS="app,device_host,ai_service,llama_cpp,llama_cpp\model_lfm3_omni,llama_cpp\model_nomic_embed,manuals_default"` (drop the ones you do not want; `/TYPE=core` installs only the app and device host).

On each technician account's first start the app applies these values without asking (see "First-Run Setup Wizard" below).

#### USB Deployment Example

1. Copy `GSE-Tech-Pro-Setup.exe` and your `config.ini` to a USB drive.
2. On each tablet, run:
   ```bash
   D:\GSE-Tech-Pro-Setup.exe /SILENT /CONFIG="D:\config.ini"
   ```

#### Intune Deployment Example

1. Upload `GSE-Tech-Pro-Setup.exe` to Microsoft Endpoint Manager as a Win32 app package.
2. Set the install command:
   ```bash
   GSE-Tech-Pro-Setup.exe /SILENT /CONFIG="%TEMP%\gse-config.ini"
   ```
3. Include your `config.ini` in the deployment payload and copy it to `%TEMP%` before running the installer (via a detection script or pre-install task).

## First-Run Setup Wizard

After an interactive install, setup starts the app with `--first-run-wizard`, which opens **Shop setup**:

1. **Shop name** — appears on work orders and printouts
2. **Units** — imperial or metric (can be overridden per reading)
3. **Technicians** — one per line, for the technician dropdown. Names are only added, never removed.
4. **Devices** — the adapters setup listed, shown for reference. Pick the default VCI in Settings › Vehicle interfaces once it is connected (device names are not matched automatically).

The dialog is pre-filled from `C:\ProgramData\GSE Tech Pro\first-run-config.json` and the app's database. **Skip for now** still applies what IT put in setup. **Setup › Shop Setup…** opens the same dialog later.

After a silent install (no wizard), the app applies `first-run-config.json` on each technician account's first start and says so in the status bar. Each account applies a given file once; a new `/CONFIG` (a changed file) is applied again.

Not applied by the app: `data_dir` (each technician's database stays in their own profile), and `allow_cloud` (cloud AI stays off until an administrator turns it on in Settings › AI service). Both are reported in the status bar. `install_local_model` and `shop_server_url` are used by setup itself.

## Upgrading

To upgrade GSE Tech Pro:

1. Run the new version's `GSE-Tech-Pro-Setup.exe`.
2. Setup never opens, backs up or deletes the database; the app migrates it on its next start.
3. **User data is preserved:** work orders, equipment records, manuals, and settings remain intact.
4. Only application files in `C:\Program Files\GSE Tech Pro\` are replaced.

### USB Update Channel

For shops without internet access:

1. Download the update package on a connected computer.
2. Copy to USB drive and transfer to tablets.
3. Run the installer as above — it detects the existing installation and upgrades in place.

### OEM Data Package Updates

A new setup carries the newest OEM packages. On the app's next start each technician account's app runs the same
check (`OemBundledPackageSync`) against the machine-wide store:

- A package the tablet never had is installed. A package in use is upgraded only when the bundled version is newer
  than every version on the tablet; the replaced version is kept for roll back.
- A package a technician **removed** is never added back, and a **roll back** is not undone.
- Every file is checked (hashes, schema, app version range) before anything changes; a bad file is listed in the
  diagnostic log and the package in use stays as it was.

Between app releases, packages can also be installed by hand from **Setup › OEM Packages › Install from folder…**
(for example a USB drive with `.gseoem` files).

> **Caveat:** the bundled packages are derived from vendor diagnostic data (NEXIQ ODX/PDX output). Their
> redistribution rights are unverified, like the Hantek SDK. To ship without them, untick the component or remove the
> `oem_packages` `[Files]` line from `installer/GSE-Tech-Pro-Setup.iss`.

## Uninstalling

To uninstall GSE Tech Pro:

- **Via Settings:** Windows Settings → Apps → Installed apps → GSE Tech Pro → Uninstall
- **Via Control Panel:** Programs and Features → GSE Tech Pro → Uninstall

Uninstall never deletes a technician's database (`%LOCALAPPDATA%\GseTechPro`) or the installed OEM packages (`C:\ProgramData\GseTechPro\oem`). It asks whether to remove the default manuals and setup files in `C:\ProgramData\GSE Tech Pro` (default: No). A silent uninstall keeps them.

## Pre-Staging Manuals

To deploy a manual library across multiple tablets:

1. Import manuals on one tablet using the app's manual import feature.
2. Copy the `%APPDATA%\GSE Tech Pro\Manuals` folder to a USB drive or network share.
3. On each target tablet, copy the manuals folder to its `%APPDATA%\GSE Tech Pro\Manuals` location.
4. The app will detect and index the new manuals on next launch.

Alternatively, include the manual library in your silent install config by setting up a shared network location for manuals.

## Troubleshooting

### Installer Fails to Start

- Verify Windows 11 (64-bit) is installed.
- Check that at least 10 GB of disk space is available.
- Run the installer as Administrator.

### App Won't Launch After Install

- Ensure .NET 8 Desktop Runtime (both x64 and x86) are installed: check Windows Settings → Apps → Installed apps.
- Verify the Windows App SDK is present.
- Check the event log for WinUI-related errors.

### AI Service Not Responding

- The AI service starts `llama-server.exe` itself (two processes: chat and embeddings). After 10 idle minutes it stops them to free RAM; the next question starts them again, so the first answer after a break is slower.
- Check that the GGUF files exist in `C:\Program Files\GSE Tech Pro\models\` and that `AiService\config\config.yaml` points at them (`llama_server.binary`, `llama_server.model`, `llama_server.embedding.model`).
- If `llama-server.exe` exits at once, check that `llama.cpp\` contains the app-local VC++ runtime DLLs (`MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll`). If they are missing, or the error names one of them, run `vc_redist.x64.exe` from Microsoft (https://aka.ms/vs/17/release/vc_redist.x64.exe) **as administrator**. Setup's log (`%TEMP%\Setup Log *.txt`) shows the redistributable's exit code. A 2016-era `System32\MSVCP140.dll` (14.0.23918.0) crashes llama.cpp with `0xC0000005` even though the file is present.
- All AI ports are on 127.0.0.1 only (8765 AI service, 8081 chat model, 8082 embeddings); no firewall rule is needed or wanted.
- Upgrading from 0.3.x: setup stops and deletes the old `GSE-Ollama` service. If it is still listed in Services, run `sc delete GSE-Ollama` as administrator.

### Device Host Issues (J2534/RP1210)

- Ensure the vendor driver is installed separately for your diagnostic adapter.
- Check that `GseTechPro.Devices.Host32.exe` is running in Task Manager when a device tool is open.
- Verify the 32-bit .NET runtime is installed (required for loading 32-bit vendor DLLs).

### Log Locations

| Component | Log Location |
|-----------|--------------|
| App logs | `%APPDATA%\GSE Tech Pro\Data\logs\app.log` |
| AI service logs | `%APPDATA%\GSE Tech Pro\Data\logs\ai-service.log` |
| Device host logs | `%APPDATA%\GSE Tech Pro\Data\logs\device-host.log` |

## Phase 8 Features (Implemented)

The full installer includes the following production features:

### Code Signing
Authenticode code signing is supported via environment variables. Set `SIGNTOOL_CERT` and `SIGNTOOL_PASS` before building the installer to sign all binaries with your certificate. The installer uses DigiCert timestamping for long-term validity.

### Runtime Bundling
The installer bundles self-contained .NET 8 Desktop Runtime (both x64 and x86) and Windows App SDK, so no separate runtime installation is required on target tablets. This enables true offline deployment with zero prerequisites.

### Building the Setup
Needs Inno Setup 7, the .NET 8 SDK and uv on the build PC, plus these files in `Reference\` (git-ignored, see each `PINNED.txt`): `llama.cpp\`, `vcredist\vc_redist.x64.exe`, `python\python-3.12.10-embed-amd64.zip`, `models\lfm3-omni.gguf` + `models\nomic-embed-text.gguf`, and `HT6074BE_SDK\Dll\x64\` (`HTHardDll.dll`, `HTSoftDll.dll`, `HTDisplayDll.dll`, `MeasDll.dll`).

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

It publishes the app (win-x64) to `installer\build\app` and the device host (win-x86) to `installer\build\host32`, builds the embedded Python if it is missing, and writes `installer\Output\GSE-Tech-Pro-Setup-<version>.exe`. `-NoModels` builds a test setup without the GGUF files (a release build stops if they are missing). With `SIGNTOOL_CERT`/`SIGNTOOL_PASS` set it signs with signtool; otherwise it warns and builds unsigned.

> **Licence:** Inno Setup 7.1.1 on the dev PC prints "Non-commercial use only" on every compile. Before shipping GSE Tech Pro commercially, check Inno Setup's licence terms (a commercial licence, or WiX instead): owner decision.

### Embedded Python for the AI Service
`{app}\Python` is Python's official Windows embeddable package plus every package in `ai-service/pyproject.toml` (the OCR packages `pypdfium2` and `winrt-*` included). Setup never runs pip. Build it before compiling the installer:

1. Put `python-3.12.*-embed-amd64.zip` (python.org, "Windows embeddable package (64-bit)") in `Reference\python\` and its sha256 in `Reference\python\PINNED.txt` as `sha256 <hash>`.
2. Run `powershell -ExecutionPolicy Bypass -File installer\build-python-embedded.ps1` (needs `uv` and PyPI access on the build PC). It installs `installer\python-requirements.lock.txt` (hash-pinned; `-UpdateLock` re-resolves it after a `pyproject.toml` change) into `ai-service\dist\python-embedded`.
3. The script then copies the runtime and the service into a temp folder in the installed layout and runs `installer\check_embedded_python.py` with the embedded `python.exe`: imports, prompts, sqlite-vec, migrations on a new database, Windows OCR bindings, `python -m app.main --help`. A failed check fails the build.

`{app}\AiService` mirrors `ai-service\` (`app\`, `tools\`, `rag\`, `ingest\`, `recommender\`, `voice\`, `vision\`, `prompts\`) plus `migrations\` (the app's SQL files, for the AI service's schema safety net) and `config\config.yaml` (written by setup). The dev `app\config.yaml` is not shipped. `python312._pth` puts `..\AiService` on the import path, so the service starts with `{app}\Python\python.exe -m app.main --config {app}\AiService\config\config.yaml`.

### Local Model Runtime (llama.cpp, Phase 10A)
The full install bundles the pinned llama.cpp `llama-server.exe` and the GGUF models. There is **no Windows service**: the AI service starts `llama-server` on 127.0.0.1 when it starts, stops it after the idle timeout and on exit (ADR-012). The old `GSE-Ollama` service from 0.3.x is removed during upgrade and on uninstall.

### AI Routing: Shop Server and Cloud (ADR-013)
- **Default: this tablet only.** Nothing leaves the tablet.
- **Shop server (optional):** set `shop_server_url` under `[ai]` in the silent-install config, or edit `routes.shop_server` in `AiService\config\config.yaml`. If the proxy needs a key, store it in Windows Credential Manager (generic credential, internet/network address `GSE Tech Pro AI`, user name = the `key_name` in config).
- **Cloud (off by default):** the owner's hosted inference server (OpenAI-compatible API). Needs, in `config.yaml`: `routes.cloud.enabled: true`, `model: "openai/<model it serves>"` and `api_base: "https://<server>/v1"` (https is required). It also needs the tablet's API key from the owner's website in Windows Credential Manager under `gse-cloud-api-key`, **and** an administrator turning the cloud on in Setup > AI service. Job details go to the cloud only if the administrator also allows that. If a tablet is lost, revoke its key on the website; that tablet then answers from its own model only.
- **Never put a key in `config.yaml` or the `.ini`.** The AI service refuses to start if its config contains one.
- To store a key, run as the tablet user (it prompts; the key is not echoed or logged): `"C:\Program Files\GSE Tech Pro\Python\python.exe" -m keyring set "GSE Tech Pro AI" <key_name>`.

### Model Download Progress Indication
During installation of large AI models (lfm3-omni ~1.1 GB, nomic-embed-text ~146 MB), the installer displays progress messages indicating which model is being installed and its approximate size.

### Driver Presence Detection
After installation, the installer automatically detects missing vendor diagnostic drivers (TOPDON RLink X3, Nexiq USB-Link, Noregon DLA+, PicoScope, Hantek 6074BE) and displays guidance for installing them separately from manufacturer websites. This does not affect core app functionality.

### Automatic Update Checking
An optional "Check for updates on startup" task is available during installation. When enabled, the app checks an online update channel (`updates.commercialtruckandauto.com`) for new versions and prompts the user to download updates. The check fails silently when offline (offline-first design).
