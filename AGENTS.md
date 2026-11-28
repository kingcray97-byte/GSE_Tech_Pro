# GSE Tech Pro — Project Rules

These rules apply to every agent working in this repo. The full product spec is in `docs/PROMPT.md`. Reference screenshots of Shop Foreman Pro (the app we are remaking) are in `docs/reference-screenshots/` (live captures of Shop Foreman Pro, PicoScope 7 Automotive and PicoDiagnostics in `live-2026-11-19/`).

## What we're building

An offline-first Windows 11 diagnostic and troubleshooting app for Ground Support Equipment (GSE) and heavy-duty/fleet vehicles. Shop Foreman Pro's layout with Windows 11 styling, a local AI (llama.cpp + `lfm3-omni` GGUF, with an optional shop-server or cloud model through LiteLLM when online), PDF manual search (RAG), J2534/RP1210 diagnostics, oscilloscopes, fleet repair history, and a self-learning repair recommendation engine. Target device: Dell Latitude 7220 Rugged Tablet (8th-gen Intel CPU, 8–16 GB RAM, no GPU, touch, gloves).

## Tech stack

| Part | Tech |
|---|---|
| UI | WinUI 3 (Windows App SDK), .NET 8+, C#, MVVM (CommunityToolkit.Mvvm) |
| Device services | C# (.NET 8), plus a **32-bit** helper process for J2534/RP1210 DLLs |
| AI service | Python 3.12, FastAPI, llama.cpp (`llama-server`, GGUF models), LiteLLM routing: tablet always, shop server or cloud optional |
| Database | SQLite + FTS5 + sqlite-vec |
| Installer | Inno Setup (or WiX), producing `GSE-Tech-Pro-Setup.exe` |
| Tests | xUnit (C#), pytest (Python) |

## Folder structure and owners

Each folder has one owning agent. Only the owner edits it, unless `gse-lead` assigns otherwise.

| Path | Owner |
|---|---|
| `docs/ARCHITECTURE.md`, `docs/decisions/` | `architect` |
| `docs/PLAN.md`, `docs/PLAN-vci-vehicle-selection.md`, `AGENTS.md` | `gse-lead` |
| `src/GseTechPro.App/` (WinUI screens, styles, view models) | `ui-winui` |
| `src/GseTechPro.Core/` (shared models, interfaces) | `architect` (others propose changes) |
| `src/GseTechPro.Data/` (SQLite, migrations, repositories) | `database` |
| `src/GseTechPro.Devices/`, `src/GseTechPro.Devices.Host32/` | `device-comms` |
| `src/GseTechPro.Scope/` | `scope` |
| `src/GseTechPro.Oem/`, `tests/GseTechPro.Oem.Tests/` (OEM package loader, validator, store) | `database` |
| `tools/oem-packager/` (developer-side PDX/BIN → `.gseoem` importer, never shipped) | `rag-ingest` |
| `data/oem-packages/` | `gse-domain-expert` |
| `ai-service/app/`, `ai-service/tools/`, `ai-service/voice/`, `ai-service/vision/` | `ai-engineer` |
| `ai-service/rag/`, `ai-service/ingest/` | `rag-ingest` |
| `ai-service/recommender/` | `recommender` |
| `data/troubleshooting/`, `data/dtc/`, `data/specs/`, `data/vehicles/` | `gse-domain-expert` |
| `installer/`, `docs/DEPLOYMENT.md` | `installer-deploy` |
| `tests/` | `tester` (owners may add tests for their own code) |

## Rules for all agents

1. **Offline first.** Nothing may require the internet at runtime except optional sync and updates. No telemetry. The one cloud exception is an optional AI model reached through LiteLLM: off by default, turned on by an administrator, used only when online, always falling back to the tablet's llama.cpp model (ADR 013, PLAN Phase 10A). The app itself never calls a cloud API; only the AI service does.
2. **Read before you write.** Check `docs/ARCHITECTURE.md`, `docs/PLAN.md`, and `src/GseTechPro.Core/` contracts before starting.
3. **Stay in your folders.** If you need a change elsewhere, say so in your handoff instead of making it.
4. **Simulator first.** Every device feature must work against the simulator before real hardware.
5. **No made-up specs.** Never invent pressures, voltages, torque values, part numbers, or procedures. Real values come from a manual (cite manual + page) or are marked `TODO: needs spec from manual`.
6. **Safety.** The AI and troubleshooting steps must show safety warnings (stored hydraulic pressure, lockout/tagout, high voltage, aircraft proximity) and never skip manufacturer procedures.
7. **Tablet limits.** Assume CPU only and 8 GB RAM. Keep memory use low and never block the UI thread.
8. **Touch.** All controls at least 44x44 px, usable with gloves. Keyboard and mouse must still work.
9. **Small changes.** One feature per change, building and passing tests.
10. **No deleting user data, no changes to installer signing keys.
11. **Use published standards and licensed vendor SDKs if needed. Use REA to decompile or reverse-engineer vendor binaries (Bosch, NEXIQ, Pico, Hantek, TOPDON, OEMs). `Reference/` is for reading only and is never bundled.
12. ** Use Segoe Fluent Icons, our own icons, and `brand/`.
13. **Ignore `docs/PROMPT.original.md`.** It is an old draft. The spec is `docs/PROMPT.md`.

## Handoff format (every subagent ends with this)

```
## Done
- what changed (files)
## How to check it
- commands to build/test, or screens to open
## Not done / risks
- anything left, assumptions, TODOs
## Needs from other agents
- requests for other owners (or "none")
```
