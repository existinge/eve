# Security Policy

## Execution & Privilege Boundaries

EVE is designed around strict least-privilege execution:

1. **Non-Elevated UI:** `EVE.exe` runs as a standard user process and never installs a permanently elevated background service.
2. **Single-Elevation Worker:** Administrator privileges are requested at most once per tuning session via a temporary `eve-cli.exe --apply-manifest` process, and **only** when a selected fix requires HKLM/service access. HKCU-only sessions require zero elevation.
3. **Manifest Authorization:** An integrity hash alone is never treated as authorization. The elevated worker independently validates:
   - SHA-256 manifest integrity hash
   - 10-minute manifest TTL (prevents replay of stale manifests)
   - Current hardware `MachineFingerprint`
   - Compiled-in allowlist of authorized non-Guided intervention IDs (arbitrary shell commands are structurally impossible)
   - Strict sub-item identifier sanitization (rejects path separators and traversal sequences)
4. **Transactional Rollback:** Original registry values and startup entries are recorded prior to modification. Mid-session exceptions automatically roll back prior writes in that session.
5. **No Ring-0 Drivers:** EVE does not ship or load unsigned kernel drivers (such as WinRing0).
6. **Security Preservation:** EVE never disables Windows Defender, VBS/HVCI, Windows Update, or system servicing components automatically.

## Reporting a Vulnerability

If you discover a security issue, privilege-escalation vector, or rollback bug, please open a private security advisory on GitHub or report it directly to the repository maintainer with reproduction steps.
