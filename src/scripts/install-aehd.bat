@echo off
title Install Google AEHD v2.2 Hypervisor Driver
echo ============================================================
echo   Google AEHD v2.2 (Android Emulator Hypervisor Driver)
echo   No Windows reboot required. Does not enable Hyper-V.
echo ============================================================
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator ^(UAC^) permission...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
set "AEHD_DIR=%~dp0..\..\runtime\aehd\extracted"
if not exist "%AEHD_DIR%\silent_install_safe.bat" (
    echo ERROR: Extract Google AEHD v2.2 release archive into "%AEHD_DIR%" first.
    pause
    exit /b 1
)
cd /d "%AEHD_DIR%"
call silent_install_safe.bat
echo.
echo === Service Status ===
sc query aehd
echo.
echo === Emulator Accelerator Check ===
"%LOCALAPPDATA%\Android\Sdk\emulator\emulator.exe" -accel-check
echo.
echo Done! You can close this window now.
pause
