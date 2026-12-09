@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -OutputDir "%~dp0." -RestartRunning
if errorlevel 1 (
    echo [ERROR] Build failed. If .NET 8 SDK is missing, see the README (Build section).
    pause
    exit /b 1
)
echo [OK] Built LyricBridge.exe in this folder.
endlocal
