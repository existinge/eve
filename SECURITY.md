# Security Policy & Verifiable Trust

## Execution & Privilege Boundaries

EVE is designed around strict least-privilege execution and exact reversibility:

1. **Non-Elevated UI:** `EVE.exe` runs as a standard user process and never installs a permanently elevated background service.
2. **Zero-Elevation Default Path:** User-scoped tuning (Game Mode, Game DVR, browser background policies, redundant Game Bar overlay hooks, DirectX Flip-Model, per-user startup debloating, and NVAPI DRS BaseProfile settings) executes with **zero Administrator elevation**.
3. **Single-Elevation Worker:** Administrator privileges are requested at most once per tuning session via a temporary `eve-cli.exe --apply-manifest` process, and **only** when a selected intervention requires HKLM or power-scheme access.
4. **Manifest Authorization:** An integrity hash alone is never treated as authorization. The elevated worker independently validates:
   - SHA-256 manifest integrity hash
   - 10-minute manifest TTL (prevents replay of stale manifests)
   - Current hardware `MachineFingerprint`
   - Compiled-in allowlist of authorized non-Guided intervention IDs (arbitrary shell commands are structurally impossible)
   - Strict sub-item identifier sanitization (rejects path separators and traversal sequences)
5. **Write-Ahead HMAC Recovery Journals:** Before any OS, registry, power-plan, or NVAPI DRS setting is modified, EVE records the exact typed original value in an HMAC-SHA256 authenticated write-ahead journal (`SchemaVersion 3`, length-prefixed canonical encoding). Rollback verifies read-back state and refuses to silently overwrite values modified outside EVE.
6. **No Ring-0 Drivers:** EVE does not ship or load unsigned kernel drivers (such as WinRing0).
7. **Security Preservation:** EVE never disables Windows Defender, VBS/HVCI, Windows Update, or system servicing components automatically.

## Verifiable Build Provenance & Integrity

Every CI build in [`.github/workflows/ci-release.yml`](.github/workflows/ci-release.yml) builds `EVE.exe`, `eve-cli.exe`, and `Eve.Core.dll` from source on `windows-latest`, runs the full test suite (`Eve.Tests.exe`), emits `SHA256SUMS.txt` and an SPDX SBOM (`EVE.spdx.json`), and generates GitHub Artifact Attestations (`actions/attest-build-provenance@v2`).

Users can verify any downloaded release artifact with GitHub CLI:

```powershell
gh attestation verify EVE.exe --owner existinge
Get-FileHash EVE.exe -Algorithm SHA256
```

## External Trust Program Status (Honest Ledger)

EVE does **not** fabricate or display unearned badges. Current status of external open-source trust programs:

| Program | Current Status | Repository Readiness | Owner Action Required |
| :--- | :--- | :--- | :--- |
| **GitHub Build Provenance Attestations** | Configured in CI | `.github/workflows/ci-release.yml` ready | Verify workflow run on next push/tag |
| **OpenSSF Best Practices Badge** | Not yet enrolled | `SECURITY.md`, automated tests, reproducible build ready | Register repository at `bestpractices.dev` |
| **OpenSSF Scorecard** | Not yet enabled | Least-privilege workflow permissions configured | Enable Scorecard GitHub Action / branch protection |
| **SignPath Foundation (Free OSS Authenticode Signing)** | Not yet applied | Public OSS repo, reproducible CI build, clear security policy | Submit project application at `signpath.org` after initial tagged release |

## Reporting a Vulnerability

If you discover a security issue, privilege-escalation vector, or rollback bug, please open a private security advisory on GitHub or report it directly to the repository maintainer with reproduction steps.
