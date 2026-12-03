# EVE — APEX: Independent Expert Reference Plan Evaluation

This document evaluates EVE against **independently reasoned expert tuning plans** (written from first-principles hardware/OS/driver engineering, not copied from EVE's rules) across unfamiliar multi-factor systems. The goal is to expose real gaps honestly.

---

## Scenario Evaluation Matrix

### Scenario E1: Dual-CCD `Ryzen 9 7950X3D` + `RTX 4070 Ti` + `1440p 240Hz VRR` + `OBS x264` + `Game DVR` + `CS2` & `GTA5`
- **Independent Expert Plan:**
  1. Preserve Windows core parking (AMD 3D V-Cache Performance Optimizer relies on parking the frequency CCD during games).
  2. Switch OBS from software `x264` to hardware `NVENC` while preserving quality target.
  3. Disable duplicate Windows Game DVR background recording.
  4. Use per-game NVIDIA DRS profiles (`Prefer Max Performance` per-game while keeping desktop at `Optimal Power`; `Low Latency = On` for `GTA5.exe` DX11 non-Reflex only, deferring `cs2.exe` to native NVIDIA Reflex).
  5. Consider in-game Reflex + VRR frame cap (`~237 FPS`) and verify BIOS EXPO memory speed.
- **EVE Actual Result:**
  - **Discovered & Executable:** Refused `cpu.core_parking_ac` (protected dual-CCD X3D!), diagnosed `BackgroundContention`, executed `app.obs_optimization` (`obs_x264 → jim_nvenc`), disabled `debloat.game_dvr_capture`, applied tailored `gfx.nvidia_app_profiles` (correctly skipped Low Latency on CS2), and rolled back all changes cleanly.
  - **Missed / Out-of-Scope (Honest Gap):** Cannot directly verify BIOS EXPO/XMP training state or edit in-game CS2/GTA5 video config files.

### Scenario E2: VRAM-Constrained `8 GB RTX 3070` at `1440p` + Healthy OS/Driver Defaults + `1420 MB` Shared Spillover
- **Independent Expert Plan:**
  1. Recognize that OS/driver defaults are already clean — do **not** prescribe placebo Windows tweaks.
  2. Diagnose active VRAM exhaustion (`7850/8192 MB` + `1420 MB` shared PCIe spillover) and `96%` GPU saturation as the primary root cause of `28 FPS` 1% lows.
  3. Recommend reducing in-game texture pool / ray tracing, enabling DLSS/upscaling, and closing GPU-accelerated background browsers.
- **EVE Actual Result:**
  - **Discovered:** `PerformanceDiagnosisEngine` flagged `VramPressure`, `GpuBottleneck`, and `PoorFramePacing` with `UnresolvedDespiteDefaults = true` instead of falsely declaring the system "Healthy".
  - **Missed / Out-of-Scope (Honest Gap):** Cannot automatically adjust in-game texture/DLSS settings (user must adjust in game).

### Scenario E3: Hybrid `Intel i7-13700K` + Unvalidated Ethernet NIC + 0 Games + `Chrome (1850 MB)` + `OBS` + `Discord`
- **Independent Expert Plan:**
  1. Preserve core parking on Hybrid Intel P+E architecture (Windows Thread Director).
  2. Do not write unvalidated NIC registry strings if driver NDI enums are absent.
  3. Do not expand shader cache when 0 games are installed and no stalls are observed.
  4. Protect `obs64` and `Discord` from background throttling while identifying `chrome` as a background contender eligible for EcoQoS / background-mode policy.
- **EVE Actual Result:**
  - **Discovered & Protected:** Refused `cpu.core_parking_ac`, `net.adapter_power_saving`, and `gfx.nvidia_shader_cache_size`; `ProcessOptimizer` protected `obs64` & `Discord` and identified `chrome` for EcoQoS.
  - **Unnecessary Modifications:** `0`.

---

## Aggregate Gap Summary

| Metric | Result across E1–E3 |
| :--- | :--- |
| **Incorrectly attributed limitations** | `0` |
| **Unnecessary or harmful modifications** | `0` (dual-CCD X3D, hybrid Intel, unvalidated NIC, and zero-pressure shader cache all refused) |
| **Quality & functionality preservation** | Preserved OBS quality target, native Reflex, Discord/OBS scheduling, and Game Mode |
| **Real remaining gaps exposed** | BIOS XMP/EXPO verification, in-game graphics/upscaler tuning, AMD ADLX & Intel IGCL native per-app driver profiles, safe non-WinRing0 CPU package thermal telemetry |
