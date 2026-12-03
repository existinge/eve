# SignPath Foundation — Free Open-Source Code Signing Readiness Dossier

> **Status:** Not yet applied / not yet signed. EVE does **not** claim Authenticode signing until SignPath Foundation approves the project and CI signs a published release.

## 1. Eligibility Requirements (SignPath Foundation Open Source Program)

- **Open-Source License:** Public GitHub repository (`https://github.com/existinge/eve`) under a recognized OSI license.
- **No Commercial/Monetized Binary Distribution:** Free, open-source Windows efficiency engine with zero adware, zero telemetry sales, and zero bundled offers.
- **Reproducible CI Build:** Binaries (`EVE.exe`, `eve-cli.exe`, `Eve.Core.dll`) are compiled directly from source on GitHub Actions (`windows-latest`) via `.github/workflows/ci-release.yml` with zero third-party binary NuGet dependencies.
- **Security & Privacy Policy:** Documented in `SECURITY.md` (non-elevated UI, single-elevation manifest-authorized worker, write-ahead HMAC rollback, zero Ring-0 drivers).

## 2. Owner Actions Required to Obtain Signing

1. Publish a tagged release (e.g., `v0.1.0-alpha`) and confirm `.github/workflows/ci-release.yml` completes green with uploaded artifacts and GitHub Artifact Attestations.
2. Submit the Open Source Project Application at `https://signpath.org/projects/submit/` referencing:
   - Repository URL: `https://github.com/existinge/eve`
   - Build workflow: `.github/workflows/ci-release.yml`
   - Privacy & Security Policy: `SECURITY.md`
   - Team / Approver GitHub handle(s)
3. Once approved, configure SignPath's GitHub App and add the `signpath/github-action-submit-signing-request` step to `.github/workflows/ci-release.yml` on tagged releases.
4. Only after a signed release is verified via `Get-AuthenticodeSignature EVE.exe` should signing status be marked active in `SECURITY.md` / `README.md`.
