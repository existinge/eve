# OpenSSF Best Practices & Scorecard Participation Checklist

> **Status:** Repository infrastructure prepared; external enrollment and badge issuance are **pending owner registration**. EVE does not display unearned badges.

## Repository Readiness (Completed in Codebase)
- [x] `SECURITY.md` documenting privilege boundaries, vulnerability reporting, and release verification.
- [x] Automated CI build and test execution (`.github/workflows/ci-release.yml`).
- [x] Reproducible zero-dependency `.NET Framework 4.8` build with `SHA256SUMS.txt`, SPDX SBOM (`EVE.spdx.json`), and GitHub Artifact Attestations (`actions/attest-build-provenance@v2`).
- [x] OpenSSF Scorecard workflow added (`.github/workflows/scorecard.yml`) with least-privilege permissions.

## Owner Actions Required
1. **Verify CI Runs on GitHub:** Confirm both `EVE CI & Verifiable Release` and `OpenSSF Scorecard` workflows succeed on `https://github.com/existinge/eve/actions`.
2. **Branch Protection:** Enable GitHub branch protection on `main` (require status checks and prevent force pushes) to satisfy OpenSSF Scorecard branch-protection checks.
3. **Register at OpenSSF Best Practices:** Create a project entry at `https://www.bestpractices.dev/` for `https://github.com/existinge/eve` and complete the Passing-level questionnaire.
4. **Update `SECURITY.md`:** Link the live Best Practices project ID and Scorecard badge only after they are externally issued.
