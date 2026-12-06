param([string]$OutputDir, [switch]$RestartRunning)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$release = if ($OutputDir) { [IO.Path]::GetFullPath($OutputDir) } else { Join-Path $PSScriptRoot 'release' }
$exe = Join-Path $release 'LyricBridge.exe'
$rootOutput = [IO.Path]::GetFullPath($release).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) -eq [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$publishDir = if ($rootOutput) { Join-Path $PSScriptRoot 'obj\root-package' } else { $release }
$running = @(Get-Process -Name LyricBridge -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
if ($running.Count -gt 0 -and -not $RestartRunning) { throw 'Exit LyricBridge from its tray menu first, or use -RestartRunning.' }
if ($RestartRunning) {
    foreach ($process in $running) { Stop-Process -Id $process.Id -ErrorAction Stop; $process.WaitForExit() }
}

if ($rootOutput -and (Test-Path -LiteralPath $publishDir)) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
dotnet publish (Join-Path $PSScriptRoot 'LyricBridge.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
if ($rootOutput) {
    Copy-Item -LiteralPath (Join-Path $publishDir 'LyricBridge.exe') -Destination $exe -Force
    Remove-Item -LiteralPath $publishDir -Recurse -Force
} else {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD_PARTY_NOTICES.md') -Destination $release -Force
}
Write-Host "Built: $exe"
if ($RestartRunning -and $running.Count -gt 0) {
    Start-Process -FilePath $exe -WorkingDirectory $release -WindowStyle Hidden
    Write-Host 'Restarted the newly built LyricBridge.'
}
