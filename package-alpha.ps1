$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$dist = Join-Path $root "dist"
$stage = Join-Path $dist "EVE-Alpha-Portable"
$zipPath = Join-Path $dist "EVE-Alpha-Portable.zip"

if (!(Test-Path (Join-Path $root "EVE.exe")) -or !(Test-Path (Join-Path $root "eve-cli.exe"))) {
    & (Join-Path $root "build.ps1")
}

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Copy-Item (Join-Path $root "EVE.exe") $stage
Copy-Item (Join-Path $root "eve-cli.exe") $stage
Copy-Item (Join-Path $root "Eve.Core.dll") $stage
Copy-Item (Join-Path $root "PROVING.md") $stage

$collectCmd = @"
@echo off
title EVE Read-Only Diagnostic Collector
echo ========================================================================
echo   EVE — Read-Only Diagnostic Snapshot Collector (0 System Modifications)
echo ========================================================================
echo.
echo This tool inspects hardware, displays, sensors, and Windows tuning state
echo and saves an ANONYMIZED JSON bundle (no personal paths, usernames, or
echo stream keys) to this folder.
echo.
echo It makes ZERO changes to your registry, drivers, or Windows settings.
echo.
set /p CONSENT=Type YES to run read-only diagnostic collection: 
if /I not "%CONSENT%"=="YES" (
    echo Canceled. No files were read or written.
    pause
    exit /b 1
)
echo.
"%~dp0eve-cli.exe" diagnose "%~dp0eve-diagnostic-bundle.json"
echo.
if %ERRORLEVEL% EQU 0 (
    echo Saved anonymized bundle to: %~dp0eve-diagnostic-bundle.json
    echo You may inspect this JSON file in Notepad before sharing it.
) else (
    echo Diagnostic collection failed with exit code %ERRORLEVEL%.
)
pause
"@
Set-Content -Path (Join-Path $stage "collect-diagnostic.cmd") -Value $collectCmd -Encoding ASCII

$alphaReadme = @"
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
"@
Set-Content -Path (Join-Path $stage "ALPHA-README.txt") -Value $alphaReadme -Encoding UTF8

if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path "$stage\*" -DestinationPath $zipPath -Force
$fi = Get-Item $zipPath
Write-Host ("Packaged: " + $fi.FullName + " (" + [Math]::Round($fi.Length / 1KB, 1) + " KB)") -ForegroundColor Green
