@echo off
setlocal

if exist "%~dp0LyricBridge.exe" (
    set "LYRICBRIDGE_EXE=%~dp0LyricBridge.exe"
    set "BUNDLE_DIR=%~dp0.bundle"
) else (
    if exist "%~dp0release\LyricBridge.exe" (
        set "LYRICBRIDGE_EXE=%~dp0release\LyricBridge.exe"
        set "BUNDLE_DIR=%~dp0release\.bundle"
    ) else (
        set "LYRICBRIDGE_EXE=%~dp0bridge\release\LyricBridge.exe"
        set "BUNDLE_DIR=%~dp0bridge\.bundle"
    )
)

if not exist "%LYRICBRIDGE_EXE%" (
    echo [ERROR] LyricBridge.exe not found. Build the application first.
    pause >nul
    exit /b 1
)

set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%BUNDLE_DIR%"
start "" "%LYRICBRIDGE_EXE%" --open
endlocal
