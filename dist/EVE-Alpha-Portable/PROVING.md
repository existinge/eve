# EVE — Project PROVING: Practical Capability Inventory & Validation Record

> **Honesty standard:** This document strictly separates *Implemented*, *Unit/Simulation Tested*, *Windows Integration Tested*, *Physically Executed on Real Hardware*, and *Empirically Performance-Validated*. Automated tests never substitute for physical hardware proof.

---

## 1. Practical Inventory of Executable Interventions

| Rule ID | Class | Problem Solved | Justifying Evidence | Supported Systems | Potential Quality / Functionality Impact | Physically Executed | Rollback Physically Verified | Measurable Perf Benefit Established |
|---|---|---|---|---|---|---|---|---|
| `os.game_mode` | Automatic (HKCU) | Prevents background Windows Update / scheduler interference during games | `AllowAutoGameMode == 0` | Windows 10/11 | None known on modern Windows builds | Yes (HKCU) | Yes (HKCU) | No (not yet A/B measured via elevated PresentMon) |
| `debloat.game_dvr_capture` | Automatic (HKCU) | Eliminates redundant Windows Game DVR background video encoding | `AppCaptureEnabled == 1` | Windows 10/11 | Disables Xbox Game Bar background clip recording until Undo | Yes (HKCU) | Yes (HKCU) | No (not yet A/B measured on GameDVR-on host) |
| `gfx.directx_flip_model` | Automatic (HKCU) | Enables DXGI flip-model (`SwapEffectUpgradeEnable=1`) for discovered games without overwriting `GpuPreference`/`AutoHDR`/`VRR` | Discovered game `.exe` missing `SwapEffectUpgradeEnable=1` | Windows 10/11 | Preserves existing preferences; never injects `VRROptimizeEnable=1` without confirmed VRR | Yes (HKCU) | Yes (HKCU) | No (requires elevated PresentMon frame-time A/B) |
| `gfx.fullscreen_optimizations` | Automatic (HKCU) | Restores Windows default Fullscreen Optimizations when globally disabled by legacy tweak scripts | `GameDVR_FSEBehaviorMode=2` or global FSE override flags | Windows 10/11 | Per-app `AppCompatFlags` overrides untouched | Yes (HKCU) | Yes (HKCU) | No (configuration verified; FPS unmeasured) |
| `gfx.windowed_game_optimizations` | Automatic (HKCU) | Restores Windows 11 22H2+ global flip-model optimization for windowed/borderless DX10/11 games | `Win11 >= 22621` & `DirectXUserGlobalSettings` explicitly disabled | Windows 11 22H2+ | None on modern drivers | Simulated only | Simulated only | No |
| `gfx.hybrid_gpu_routing` | Automatic (HKCU) | Routes discovered games to discrete GPU (`GpuPreference=2`) on dual-GPU laptops/desktops | Both iGPU + dGPU present & game missing `GpuPreference=2` | Hybrid Intel/AMD + NVIDIA/AMD | Higher battery draw when gaming unplugged | Simulated only | Simulated only | No (not physically tested on hybrid laptop yet) |
| `debloat.startup_and_launchers` | Optional (HKCU/HKLM, compound) | Removes explicitly user-selected non-essential startup entries | User explicitly selects specific `Run` entries (never auto-deletes) | Windows 10/11 | Selected launcher/updater will not auto-start at login until Undo | Simulated / Integration | Simulated / Integration | No |
| `os.power_plan` | Automatic (PowerScheme) | Prevents laptops or thermally constrained PCs from locking high clocks on High/Ultimate Performance | Laptop / on battery / thermally constrained + non-Balanced GUID | Windows 10/11 | Slightly slower idle-to-boost ramp on some workloads | Simulated / Integration | Simulated / Integration | No (not physically tested on laptop yet) |
| `gfx.mpo_default` | Optional (HKLM) | Restores DWM Multi-Plane Overlay when disabled via `OverlayTestMode=5` | `OverlayTestMode == 5` | Windows 10/11 | May re-expose driver-specific MPO flicker on buggy drivers (reversible via Undo) | Simulated only | Simulated only | No |
| `storage.trim_enabler` | Automatic (HKLM) | Re-enables NTFS TRIM (`NtfsDisableDeleteNotify=0`) when disabled on TRIM-capable SSD | `TrimDisabled == true` AND IOCTL `StorageDeviceTrimProperty == true` | Windows 10/11 SSDs | None; improves SSD write longevity | Simulated only | Simulated only | No |
| `debloat.background_diagtrack` | Optional (HKLM) | Disables `DiagTrack` startup policy ONLY when actively consuming measurable RAM (`>=30 MB`) or CPU (`>=5s`) | `Start != 4` AND live `Running` with measurable usage | Windows 10/11 | Disables Windows diagnostic feedback until Undo; affects startup, not running process | Simulated only | Simulated only | No |
| `gfx.nvidia_global_power_policy` | Optional (NVAPI DRS) | Switches global NVIDIA BaseProfile (`0x1057EB71`) off `Prefer Maximum Performance (1)` to `Optimal Power (5)` | NVAPI DRS `0x1057EB71 == 1` | NVIDIA R470+ (`nvapi64.dll`) | Per-game driver profiles remain untouched | Yes (NVAPI DRS live round-trip on RTX 2080 Ti) | Yes (`JournalRollback` verified `mode 5 -> 1 -> 5` and `5 -> 0 -> 5`) | Observed delta recorded on RTX 2080 Ti (see Section 3 below) |
| `cpu.timer_and_throttling` | Experimental (HKLM, restart) | Tests `GlobalTimerResolutionRequests=1` & `PowerThrottlingOff=1` ONLY when PresentMon shows unconfounded frame-time variance | Win11 22H2+ desktop, not thermal/RAM/GPU-saturated, PresentMon variance observed | Windows 11 22H2+ desktops | Higher idle power; requires reboot; automatically gated without PresentMon evidence | Simulated only | Simulated only | No |

---

## 2. Important Tuning Opportunities EVE Still Cannot Address

EVE intentionally refuses to claim or fake capabilities it does not possess:
1. **BIOS / Firmware / Memory Timings:** XMP/EXPO enablement, Resizable BAR, PBO/Curve Optimizer, fan curves, and thermal paste/airflow maintenance.
2. **GPU Undervolting & Per-Game Driver Profiles:** Voltage/frequency curves, per-application NVAPI/ADLX profiles, DLSS/FSR/XeSS preset tuning, and in-game graphics settings.
3. **Native AMD & Intel GPU Telemetry/Tuning:** `amdadlx64.dll` / `atiadlxx.dll` and Intel `ControlLib.dll` (IGCL) capability detection exists, but native power/thermal/profile tuning has **not** been validated on physical AMD or Intel GPU hardware.
4. **Network Bufferbloat & Router QoS/SQM:** Stage 6 explicitly reports `Network latency & DPC jitter` as `Unimplemented` rather than faking healthy status.
5. **Unprivileged PresentMon ETW Capture:** PresentMon ETW DXGI frame-time capture requires Administrator or `Performance Log Users` group membership on Windows.

---

## 3. Unfamiliar-System Controlled Alpha Protocol

To validate EVE beyond a single developer machine without risking user systems, use `package-alpha.ps1` to generate `dist/EVE-Alpha-Portable.zip`.

Target physical validation matrix (not yet physically collected outside this single desktop):
- [ ] Older gaming desktop (e.g., 4–6 core CPU, older GPU)
- [x] Modern high-end desktop (`AMD Ryzen 7 9800X3D` + `NVIDIA RTX 2080 Ti`, 31.6 GB RAM — tested directly)
- [ ] GPU-limited system
- [ ] CPU-limited system
- [ ] Hybrid graphics laptop (Intel/AMD iGPU + NVIDIA/AMD dGPU)
- [ ] Low-memory system (`<= 8 GB` RAM)
- [ ] AMD graphics system (native ADL/ADLX validation)
- [ ] Intel graphics system (Arc / Iris Xe IGCL validation)
- [ ] Heavily customized Windows installation
- [ ] Unmodified stock Windows 11 installation

Every alpha tester runs `collect-diagnostic.cmd` first (explicit consent prompt, strictly read-only, zero OS modifications, PII-anonymized via `DiagnosticPrivacy` allowlist).
