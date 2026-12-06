@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -OutputDir "%~dp0." -RestartRunning
if errorlevel 1 (
    echo [ERROR] Build failed. Read the messages above.
    pause
    exit /b 1
)
echo [OK] Built LyricBridge.exe in this folder.
endlocal
