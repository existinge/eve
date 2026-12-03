# EVE — Efficiency Verification Engine

**True Tuner. True Debloater. True Efficiency Engine.**

A lightweight, deterministic, hardware-adaptive Windows efficiency and verification engine with an Acrylic checklist UI, Unified Fix Compiler, single-elevation execution worker, vendor-independent telemetry, on-demand PresentMon workload verification, and EVE LAB simulation/challenge test suite.

## Build & Run

Requires Windows 10/11 x64 with built-in .NET Framework 4.8 (`csc.exe`, no external SDK required):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
.\Eve.Tests.exe
.\eve-cli.exe scan
.\EVE.exe
```

## Architecture
- `Core/` — Shared `SystemIntelligenceModel`, `EveCortex`, `InvestigationEngine`, `SensorHub`, `PresentMonWorkloadMonitor`, `FixCompiler`, `CoverageRegistry`, and adaptive `RuleLibrary`.
- `Cli/` — `eve-cli.exe` (`scan`, `quick`, `investigate`, `capture`, `tune`, `verify`, `rollback`, `diagnose`, `snapshot`, `replay`, `ledger`, and single-elevation `--apply-manifest` worker).
- `Ui/` — `EVE.exe` Windows 11 Desktop Acrylic checklist companion + `BrandAssets.cs` (`EVE — Precision Light` adaptive tray icons).
- `Tests/` — `Eve.Tests.exe` (EVE LAB isolation/matrix tests + 16-scenario Challenge Lab).
- `Assets/Brand/` — Official `EVE — Precision Light` vector/PNG/ICO brand kit.
