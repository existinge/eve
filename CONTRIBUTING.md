# Contributing to EVE

Contributions, hardware diagnostic snapshots, and bug reports are welcome!

## Building & Testing Locally

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
.\Eve.Tests.exe
```

All 44 tests in `Eve.Tests.exe` must pass before submitting changes. Never weaken test assertions to accommodate implementation bugs.

## Submitting Hardware Compatibility Snapshots

To help validate EVE on unfamiliar CPUs, GPUs, laptops, or Windows locales without modifying your PC, run the read-only diagnostic mode:

```powershell
.\eve-cli.exe diagnose .\my-snapshot.json
```

This runs with `ReadOnlySimulationMutator` (technically incapable of modifying your OS) and strips personal paths, machine fingerprints, and OBS profile names. Attach the resulting JSON using the **Hardware Snapshot** issue template.

## Engineering Principles

- Prefer capability-aware logic over hardcoded hardware constants.
- Never claim a subsystem is healthy unless meaningful checks actually executed and passed.
- Every automated fix must be reversible and verifiable.
- Keep the default checklist concise; place technical depth behind progressive disclosure.
