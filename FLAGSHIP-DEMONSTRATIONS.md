# EVE — Flagship Demonstrations Ledger (Physical Host Evidence)

> **Policy:** Negative results are valid evidence. Unperformed demonstrations remain explicitly incomplete. Zero performance gains are manufactured.

**Physical Host:** `AMD Ryzen 7 9800X3D` · `NVIDIA GeForce RTX 2080 Ti` (`r621_44`) · `31.6 GB RAM` · `3 Displays` · `Windows 11` (non-elevated session).

---

## Demonstration A — Gaming Workload Frame-Pacing & Performance Extraction

- **Status:** **Explicitly Incomplete** (not yet executed on a live 3D game in this session).
- **Reason:** Live PresentMon ETW capture requires an active 3D game workload plus Administrator (or `Performance Log Users`) privileges.
- **What Is Verified:** Simulation/integration verification (`E1`–`E4`, `C8`, `V33`) validates PresentMon v2 CSV parsing, GPU-bound vs CPU-bound vs intentional-cap classification, per-app NVAPI DRS apply/rollback, and automatic regression restoration; live physical PresentMon capture awaits an elevated gaming session.

---

## Demonstration B — Unnecessary Background Resource Consumption (Intelligent Debloating)

- **Status:** **Diagnosed & Planned Live** (user-choice 0-UAC HKCU fix; not auto-applied without user consent).
- **Original Problem:** Two active Chromium browsers on the physical host had unrestricted `BackgroundModeEnabled` policies, allowing background processes to linger after all browser windows are closed.
- **Evidence Collected:** Live `eve-cli.exe scan` (`590 ms`, `17 sensors`) inspected HKCU browser policies, startup entries, services, and running processes.
- **Competing Explanations:** User may rely on background browser extensions or push notifications after closing windows.
- **Selected Intervention:** `debloat.browser_background_mode` with per-browser `SelectableSubItem` checkboxes (`0-UAC`, write-ahead journaled).
- **Actual Executed Changes:** None applied automatically on the user's personal desktop (respects explicit user authorization).
- **Quality & Functionality Preservation:** Preserves `obs64`, peripheral utilities, and lets the user keep any browser where background extensions are intentional.

---

## Demonstration C — Elevated Desktop GPU Power Draw (System Efficiency — Authentic Negative Result)

- **Status:** **Completed Live on Physical Host (`ReasonableBehaviorConfirmed`).**
- **Original Problem:** `RTX 2080 Ti` drawing `64.3 W` outside of a game (`P0`, `7000 MHz` VRAM clock).
- **Evidence Collected (`eve-cli.exe investigate inv.gpu_activity`, `1482 ms`, `3 samples`):**
  - Average power: `64.3 W` at `28%` GPU utilization (`P0`, `7000 MHz` mem clock).
  - Windows GPU Engine per-PID attribution: `obs64` (`3D 4.0%`, `Encode 13.3%`), `dwm` (`3D 3.6%`).
  - OBS Studio Profile `'Untitled'`: `Encoder = obs_nvenc_h264_tex`, `Preset = P2`, `RateControl = CQP`, `Lookahead = False`.
  - VRAM: `2245 / 11264 MB (19.9%)`, shared spill `136 MB`; `3` active displays.
- **Competing Explanations Investigated:**
  1. Misconfigured global NVIDIA power policy (`Prefer Maximum Performance`) — ruled out via live NVAPI DRS read.
  2. Inefficient OBS encoder (`x264` or `P7 + Lookahead`) — ruled out (`obs_nvenc_h264_tex P2 CQP`, `Lookahead=False`).
  3. Legitimate active background video encoding + 3-display topology — **confirmed**.
- **Selected & Executed Interventions:** **None** (refused placebo power tweaks).
- **Measured Results & Retained Configuration:** Original configuration retained untouched (`0` disruptive changes); EVE confirmed the `64.3 W` draw is expected for active NVENC clipping + 3 displays while honestly noting sustained 3D thermals/pacing remain unmeasured.
