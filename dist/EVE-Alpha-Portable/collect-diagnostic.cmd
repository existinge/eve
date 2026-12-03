@echo off
title EVE Read-Only Diagnostic Collector
echo ========================================================================
echo   EVE ? Read-Only Diagnostic Snapshot Collector (0 System Modifications)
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
