# Changelog

All notable changes to **EVE — Efficiency Verification Engine** are documented in this file.

## [3.2.0-alpha] — 2026-12-03
### Added
- **EVE — Precision Light Brand Kit:** Embedded official multi-resolution `EVE.ico`, `64.png`, and 14 transparent dark/light taskbar-adaptive tray state icons directly into `EVE.exe` (`Ui/BrandAssets.cs`).
- **Unified Fix Compiler & Single-Elevation Worker (`Core/FixCompiler.cs`):** Compiles selected fixes into dependency-ordered, SHA-256 verified manifests with 10-minute TTL, hardware fingerprint binding, compiled-in rule allowlist, and sub-item sanitization. Zero UAC prompts for HKCU-only fixes.
- **Compound Sub-Selection & Persistent Ignore:** Individual startup app selection (`Choose apps`), persistent rule/sub-item **Ignore / Restore**, post-apply **Ignore remaining**, material-change reevaluation, and critical-finding safety guardrails.
- **EVE Challenge Lab (`Tests/ChallengeLab.cs`):** 16 held-out multi-factor, localization, TDP-scaling, security-boundary, and 20-scan memory-retention tests (44 total tests passing).

### Changed
- Replaced hardcoded desktop GPU power constant with capability-aware TDP-scaled thresholds (`EveCortex.GetElevatedDesktopPowerThresholdW`).
- Updated `PowerPlanSuitabilityRule` to check language-invariant Windows Power Scheme GUIDs alongside friendly names (supporting non-English Windows and cloned Ultimate Performance schemes).
- Audited `SysMain` evaluation so disabled Windows features are never treated as inherently optimized.
- Preserved `ScrollViewer` scroll position across checklist expansions and checkbox toggles.

### Removed
- Removed superseded v1 prototype files (`EVE.cs`, `EVEOptimizeTray.cs`) and exploratory icon scripts.
