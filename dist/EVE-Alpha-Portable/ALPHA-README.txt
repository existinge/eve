EVE Controlled Alpha & Read-Only Diagnostic Package
===================================================

Contents:
  - collect-diagnostic.cmd : Read-only anonymized diagnostic collector (asks for consent, makes 0 OS changes)
  - eve-cli.exe            : Command-line interface (scan, investigate, measure, experiment, benchmark, verify, rollback)
  - EVE.exe                : Compact Windows 11 Acrylic tray application
  - Eve.Core.dll           : Core engine library
  - PROVING.md             : Full capability inventory & validation status

Recommended first step on an unfamiliar PC:
  1. Run collect-diagnostic.cmd and type YES to generate eve-diagnostic-bundle.json (0 changes made).
  2. Optionally run: eve-cli.exe scan
  3. Optionally run: eve-cli.exe benchmark 15
  4. Any actual modification made through EVE.exe or eve-cli.exe is write-ahead journaled and reversible via Undo / eve-cli.exe rollback.
