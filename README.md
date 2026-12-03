<p align="center">
  <img src="Assets/Brand/app/EVE/128.png" alt="EVE — Efficiency Verification Engine" width="96" height="96" />
</p>

<h1 align="center">EVE — Efficiency Verification Engine</h1>

<p align="center">
  <strong>True Tuner · True Debloater · True Efficiency Engine</strong><br/>
  A lightweight, deterministic, hardware-adaptive Windows tuning and verification companion.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20x64-242C38?style=flat-square&logo=windows11&logoColor=DFEBF7" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/Runtime-.NET%20Framework%204.8-242C38?style=flat-square" alt=".NET Framework 4.8" />
  <img src="https://img.shields.io/badge/Dependencies-Zero%20External%20SDKs-147D65?style=flat-square" alt="Zero Dependencies" />
  <img src="https://img.shields.io/badge/Release-v3.2.0--alpha-315CC2?style=flat-square" alt="v3.2.0-alpha" />
  <img src="https://img.shields.io/badge/License-MIT-596674?style=flat-square" alt="MIT License" />
  <a href="https://scorecard.dev/viewer/?uri=github.com/existinge/eve"><img src="https://api.securityscorecards.dev/projects/github.com/existinge/eve/badge?style=flat-square" alt="OpenSSF Scorecard" /></a>
</p>

---

> **Core Principle:** Never assume a system is optimized. Never assume a modification is an improvement. Verify both.

**EVE** extracts useful performance where it matters, removes unnecessary background overhead where it exists, and preserves system stability, security, and user functionality — without optimization profiles, cloud accounts, bundled LLMs, or placebo registry scripts.

---

## Key Capabilities

| Pillar | What EVE Does |
| :--- | :--- |
| **Holistic 8-Stage Triaging** | Evaluates CPU, Graphics & Displays, Memory & Storage, Windows & Background, Network & Peripherals, and Applications through a shared `SystemIntelligenceModel` with cross-component reconciliation. |
| **Bounded Active Investigations** | Converts observations into executable diagnostics (e.g., multi-sample GPU P-state, VRAM clock, Windows GPU Engine per-PID attribution, OBS encoder audit, and local-gateway vs. external latency/DPC probes). |
| **Unified Fix Compiler** | Compiles only user-selected, validated fixes into a dependency-ordered, SHA-256 integrity-checked manifest with single-elevation execution (`0` UAC prompts for HKCU-only fixes) and 1-click **Undo**. |
| **True Debloater** | Supports per-app compound sub-selection (e.g., choose individual startup launchers), persistent **Ignore / Restore** preferences with material-change reevaluation, and preserves OEM hardware utilities, audio, drivers, and security. |
| **Vendor-Independent Telemetry** | Capability-driven `SensorHub` combining Windows GPU Engine & DPC counters (AMD/Intel/NVIDIA, zero kernel drivers), NVIDIA NVML (`nvidia-smi`), and native AMD ADL P/Invoke with honest `Unknown`/`Unsupported` reporting. |
| **Empirical Workload Verification** | On-demand PresentMon v1/v2 CSV capture & comparison (`Avg FPS`, `1% / 0.1% Low FPS`, `P99`, `GPU Busy %`, shader-compilation stall detection, and cross-resolution incomparability guards). |
| **EVE LAB & Challenge Lab** | 44 automated read-only simulation, combinatorial matrix, held-out fixture, adversarial security, and memory-leak tests — strictly isolated from the live OS. |

---

## Visual Identity & Adaptive Tray States

EVE uses the **Precision Light** brand system with genuine Windows 11 Desktop Acrylic translucency and 14 embedded dark/light taskbar-contrast tray icons:

<p align="center">
  <img src="Assets/Brand/preview.png" alt="EVE Precision Light Brand & Tray States" width="680" />
</p>

---

## Quick Start

### Prerequisites
- **Windows 10 / 11 (64-bit)**
- Built-in **.NET Framework 4.8** (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` — preinstalled on Windows, no Visual Studio or .NET SDK required)

### Build from Source

```powershell
git clone https://github.com/existinge/eve.git
cd eve
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

This compiles four lightweight, zero-dependency binaries:
- `EVE.exe` — Windows 11 Acrylic checklist UI & system tray companion (with embedded Precision Light icons)
- `eve-cli.exe` — Command-line interface & temporary single-elevation manifest worker
- `Eve.Core.dll` — Core engine, Cortex reasoning, Fix Compiler, SensorHub, and PresentMon analyzer
- `Eve.Tests.exe` — EVE LAB & 16-scenario Challenge Lab test suite

### Run Tests & CLI

```powershell
# Run the 44-test EVE LAB & Challenge Lab suite (100% read-only simulation)
.\Eve.Tests.exe

# Run a live comprehensive system triage
.\eve-cli.exe scan

# Run a targeted active investigation
.\eve-cli.exe investigate inv.gpu_activity
.\eve-cli.exe investigate inv.network_and_peripherals

# Export an anonymized read-only diagnostic bundle (0 host modifications)
.\eve-cli.exe diagnose .\eve-diagnostic.json

# Inspect the 7-dimension Capability Maturity Ledger
.\eve-cli.exe ledger

# Capture an on-demand PresentMon workload session (requires elevated terminal)
.\eve-cli.exe capture r5apex.exe 15 Low-Competitive
```

---

## Repository Structure

```text
eve/
├── Core/
│   ├── Models.cs                # Shared SystemIntelligenceModel, checks, manifests, workload sessions
│   ├── Abstractions.cs          # ISystemProbe, ISystemMutator, ISensorProvider, IWorkloadMonitor, ICortexAdvisor
│   ├── Cortex.cs                # Deterministic offline fact-graph, hypotheses, cross-system reconciliation
│   ├── CoverageAndMaturity.cs   # Independent subsystem coverage contracts & 7-dimension maturity ledger
│   ├── Sensors.cs               # Windows GPU Engine/DPC counters, NVIDIA SMI, AMD ADL P/Invoke, Intel probe
│   ├── Investigations.cs        # Bounded active diagnostics (GPU/OBS, Cooling, Network/DPC, Memory)
│   ├── Rules.cs                 # Hardware-adaptive, reversible optimization & debloating rules
│   ├── FixCompiler.cs           # Manifest compilation, SHA-256 + allowlist + TTL security, single-elevation runner
│   ├── PresentMon.cs            # On-demand PresentMon v1/v2 analyzer & comparability comparator
│   ├── WindowsProbe.cs          # Live Windows discovery & transactional registry/power mutator
│   └── Engine.cs                # 10-stage pipeline, transactional execution, rollback, persistent preferences
├── Ui/
│   ├── EveApp.cs                # Compact Windows 11 Desktop Acrylic checklist & tray companion
│   └── BrandAssets.cs           # Embedded Precision Light icon loader & taskbar contrast adaptation
├── Cli/
│   └── Program.cs               # CLI commands & elevated --apply-manifest worker
├── Tests/
│   ├── TestRunner.cs            # EVE LAB isolation, matrix, PresentMon, rollback & A/B tests
│   └── ChallengeLab.cs          # 16 held-out multi-factor, localization, security & leak tests
├── Assets/Brand/                # Official EVE — Precision Light SVGs, PNGs, and multi-resolution ICOs
├── build.ps1                    # Zero-SDK PowerShell build script
└── AssemblyInfo.cs              # Win32 assembly version metadata
```

---

## Alpha Status & Known Limitations

EVE is currently in **controlled external alpha (`v3.2.0-alpha`)**.

- **Physical Validation Scope:** Live hardware testing has been performed on an AMD Ryzen 7 9800X3D + NVIDIA RTX 2080 Ti host; cross-hardware scenarios (Intel hybrid, AMD GPUs, battery laptops, low-RAM systems, localized Windows) are validated through EVE LAB simulation and snapshot replay.
- **PresentMon Live Capture:** On-demand PresentMon ETW capture requires an elevated capture session during active 3D gameplay.
- **AMD / Intel Native GPU Telemetry:** Native AMD ADL P/Invoke (`atiadlxx.dll`) is implemented but awaiting physical AMD GPU validation; Intel IGCL native thermal/power binding is not yet implemented (`Unsupported`). Vendor-independent Windows GPU Engine per-process utilization works across all GPUs.
- **Code Signing:** Release binaries are not yet Authenticode-signed.

---

## License & Security

- Licensed under the [MIT License](LICENSE).
- See [SECURITY.md](SECURITY.md) for EVE's privilege boundaries, manifest authorization model, and rollback guarantees.
- See [CONTRIBUTING.md](CONTRIBUTING.md) for testing guidelines and how to submit anonymized hardware snapshots.
