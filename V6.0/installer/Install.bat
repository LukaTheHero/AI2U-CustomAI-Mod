@echo off
title AI2U Custom AI Endpoint - Installer
echo.
echo  ============================================
echo   AI2U Custom AI Endpoint - automatic setup
echo  ============================================
echo.
echo  This will find your AI2U installation, set up
echo  BepInEx for it, and install the mod.
echo.
echo  Nothing outside your game folder is touched.
echo.
pause
set "PS_EXE=powershell"
where powershell >nul 2>&1
if errorlevel 1 (
    if exist "%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" (
        set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
    )
)
"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer.ps1"
if errorlevel 1 (
    echo.
    echo  Setup did not finish cleanly. See the message above for details.
)
echo.
pause
