# EVE — Project APEX: Competitive Capability & Tuning Audit

> **Identity:** *More from your hardware. Less unnecessary overhead. No guesswork.*  
> **Loop:** **Discover → Extract → Refine → Verify**

## 1. The Central Product Question

**Why would someone use EVE instead of Ultimate Windows Tweaker, Winaero Tweaker, NVIDIA Profile Inspector, Process Lasso, Chris Titus Tech WinUtil, O&O ShutUp10++, CapFrameX/PresentMon, or manually following optimization guides?**

Because every existing tool forces the user to pick between **blind one-size-fits-all toggles** (tweakers/debloaters) or **raw expert-only knobs with no diagnosis or rollback** (NVPI, Process Lasso, PresentMon):

| Competitor Category | Representative Tools | What They Do Well | Where They Fail Ordinary Users | How EVE Differentiates |
| :--- | :--- | :--- | :--- | :--- |
| **Registry Tweakers** | Ultimate Windows Tweaker, Winaero Tweaker | Large catalogs of UI/OS checkboxes | Zero hardware awareness (same tweaks on 8 GB laptop and 9800X3D desktop); no conflict detection; no write-ahead undo | Hardware-adaptive rules that refuse laptop/thermal/battery hazards; unified FixCompiler + write-ahead HMAC rollback |
| **GPU Driver Profile Editors** | NVIDIA Profile Inspector (NVPI) | Deep access to hundreds of undocumented NVAPI DRS flags | Intimidating hex tables; easy to break idle power or shader caching globally; zero telemetry correlation | Reads & adjusts documented high-impact NVAPI DRS settings (`0x1057EB71` Power Mode, `0x10834FEE` Shader Cache, `0x00A879CF` Low Latency) correlated with live NVML telemetry and 1-click Undo |
| **CPU Schedulers & Power Tools** | Process Lasso, ParkControl | Core parking control, Bitsum Highest Performance, ProBalance | Requires an always-on resident service/UI; easy to pin interrupts or unpark cores on thermally constrained laptops | Zero resident service; unparks AC cores (`CPMINCORES=100`) and tunes Win11 timer/throttling strictly on plugged-in, non-thermal desktops |
| **Scripted Debloaters & Privacy Tools** | Chris Titus Tech WinUtil, O&O ShutUp10++ | Broad service/telemetry/app removal | Destructive PowerShell scripts; disables services solely because they are enabled; breaks Store/Xbox/Windows features without exact rollback | **True Debloater**: targets measurable overhead (active Game DVR, lingering Chromium background processes, stacked Game Bar overlay hooks, verified-overhead services, reversible HKCU startup items) without breaking Windows Update or Defender |
| **Frame-Time Analyzers** | CapFrameX, PresentMon | Gold-standard 1%/0.1% low and GPU-busy measurement | Passive measurement only — tells you *what* happened, never fixes anything or rolls back a regression | Integrates PresentMon directly into **controlled A/B experiments** with automatic regression restoration |
| **Vendor Suites** | NVIDIA App, AMD Adrenalin, Armoury Crate, iCUE | Vendor-specific telemetry & per-game presets | Heavy background bloat, vendor-siloed, often install redundant overlays & updaters | Lightweight, zero-bloat, cross-subsystem synthesis across CPU, GPU, displays, memory, storage, network, and background apps |

---

## 2. Practical Tuning-Deficit Audit & Project APEX Additions

Prior to APEX, EVE had strong safety/verification infrastructure (13 executable interventions), but several **high-impact, real-world tuning capabilities** were missing compared to what an expert actually tunes on a Windows PC:

### Newly Implemented Executable Capabilities in Project APEX (+6 Executable Interventions → 19 Total)

1. **NVIDIA Global Shader Cache Size (`gfx.nvidia_shader_cache_size`, 0-UAC NVAPI `0x10834FEE`)**
   - *Problem solved:* Driver default (~4 GB) shader cache evicts compiled shaders across multi-game libraries, causing sharp DX12/Vulkan recompilation stutters.
   - *Safety gate:* Only flags when `< 10 GB` (and not Unlimited) AND system drive has `>= 25 GB` free.
   - *Reversibility:* Write-ahead HMAC journaled NVAPI DRS restore.
2. **NVIDIA Low Latency Mode (`gfx.nvidia_low_latency_mode`, 0-UAC NVAPI `0x00A879CF`)**
   - *Problem solved:* Queued pre-rendered frames add 1–2 frames of input latency under high GPU load in titles without native NVIDIA Reflex.
   - *Safety gate:* Sets `On (1)` rather than `Ultra (2)` to avoid CPU-bound frame-pacing regressions; marked `Reversible · Experimental` for A/B verification.
3. **Desktop AC CPU Core Parking Unpark (`cpu.core_parking_ac`, Admin HKLM `CPMINCORES`)**
   - *Problem solved:* Windows parking CPU cores on wall-powered desktops causes 1–4 ms wake-latency micro-stutters during bursty game/audio threads.
   - *Safety gate:* Strictly refuses laptops, handhelds, battery power, and thermally constrained systems.
4. **Chromium Browser Background-Mode Debloat (`debloat.browser_background_mode`, 0-UAC HKCU Policy)**
   - *Problem solved:* Chrome, Edge, and Brave linger in the background after all windows are closed, silently holding RAM and waking CPU cores.
   - *Safety gate:* Uses documented per-user `BackgroundModeEnabled = 0` policy; zero Admin elevation; reversible via Undo.
5. **Redundant Xbox Game Bar Overlay Hook (`debloat.redundant_overlays`, 0-UAC HKCU)**
   - *Problem solved:* Stacked DXGI overlay hooks when Game Bar runs alongside OBS, Discord, NVIDIA Overlay, or Steam.
   - *Safety gate:* Only triggers when another overlay/recorder is actively running; disables `UseNexusForGameBarEnabled` while preserving Windows Game Mode (`AllowAutoGameMode`).
6. **Wired Desktop Ethernet Latency Optimization (`net.adapter_power_saving`, Admin HKLM NIC Class)**
   - *Problem solved:* Energy-Efficient Ethernet (`*EEE`) PHY sleep-wake jitter and disabled Receive Side Scaling (`*RSS`) bottlenecking packet interrupts on a single CPU core.
   - *Safety gate:* Strictly active wired Ethernet on plugged-in desktops; explicitly refuses Wi-Fi, laptops, and battery power.

### Replay Fidelity Fix
- Fixed `DiagnosticPrivacy.PowerPlanName` so cloned stock power plans (e.g., duplicated `Ultimate Performance` schemes with custom GUIDs) retain their standard category label without leaking custom user text, eliminating the `os.power_plan` live-vs-replay mismatch found in PROVING.

---

## 3. Remaining Practical Limitations (Honest Boundary)

- **AMD & Intel Native GPU Tuning:** NVAPI DRS covers NVIDIA; AMD ADLX/ADL and Intel IGCL driver-profile tuning are not yet implemented.
- **CPU Package Thermal / Sustained Boost Telemetry:** Safe non-WinRing0 CPU package temperature/PPT/PL1 telemetry remains unimplemented on Windows without vendor SDKs.
- **Unprivileged PresentMon ETW Capture:** Live PresentMon frame-time capture requires Administrator or `Performance Log Users` membership.
- **Physical Hardware Diversity:** Live physical verification to date has been executed on `Ryzen 7 9800X3D + RTX 2080 Ti (Desktop)`; laptops, AMD GPUs, Intel Arc GPUs, and low-RAM systems are validated via holistic scenario tests and await community alpha snapshots (`package-alpha.ps1`).
