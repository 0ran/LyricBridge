param([string]$OutputDir, [switch]$RestartRunning)

$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath($PSScriptRoot)
Set-Location -LiteralPath $project
$release = if ($OutputDir) { [IO.Path]::GetFullPath($OutputDir) } else { Join-Path $project 'release' }
$rootOutput = $release.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) -eq $project.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if (-not $rootOutput -and $release.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) -ne [IO.Path]::GetFullPath((Join-Path $project 'release')).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)) { throw 'OutputDir must be this package root or its release folder.' }
$exe = Join-Path $release 'LyricBridge.exe'
$running = @(Get-Process -Name LyricBridge -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
if ($running.Count -gt 0 -and -not $RestartRunning) { throw 'Exit LyricBridge from its tray menu first, or use -RestartRunning.' }
$env:NUGET_PACKAGES = Join-Path $project '.cache\nuget'
$env:DOTNET_CLI_HOME = Join-Path $project '.cache\dotnet'
$stage = Join-Path $project ('.cache\publish-' + [Guid]::NewGuid().ToString('N'))
try {
    dotnet publish (Join-Path $project 'LyricBridge.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -p:NuGetAudit=false -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    $stagedExe = Join-Path $stage 'LyricBridge.exe'
    if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) { throw 'Publish output is missing LyricBridge.exe.' }
    $extraFiles = @(Get-ChildItem -LiteralPath $stage -Force | Where-Object { $_.Name -ne 'LyricBridge.exe' })
    if ($extraFiles.Count -gt 0) { throw ('Single-file publish contains extra files: ' + ($extraFiles.Name -join ', ')) }
    $testData = Join-Path $stage 'self-test-data'
    $report = Join-Path $testData 'self-test.json'
    $testArgs = @('--self-test', '--data-dir', ('"{0}"' -f $testData), '--report', ('"{0}"' -f $report))
    $test = Start-Process -FilePath $stagedExe -ArgumentList $testArgs -WindowStyle Hidden -Wait -PassThru
    if ($test.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $report -PathType Leaf)) { throw 'Published executable self-test failed; existing package was not replaced.' }
    if ($RestartRunning) { foreach ($process in $running) { Stop-Process -Id $process.Id -ErrorAction Stop; $process.WaitForExit() } }
    if (-not (Test-Path -LiteralPath $release -PathType Container)) { New-Item -ItemType Directory -Path $release -Force | Out-Null }
    $previousExe = Join-Path $stage 'previous-LyricBridge.exe'
    try {
        if (-not $rootOutput) { Copy-Item -LiteralPath (Join-Path $project 'THIRD_PARTY_NOTICES.md') -Destination $release -Force }
        if (Test-Path -LiteralPath $exe -PathType Leaf) {
            [IO.File]::Replace($stagedExe, $exe, $previousExe)
        } else {
            [IO.File]::Move($stagedExe, $exe)
        }
    }
    catch {
        if ((Test-Path -LiteralPath $previousExe -PathType Leaf) -and -not (Test-Path -LiteralPath $exe)) {
            [IO.File]::Move($previousExe, $exe)
        }
        if ($RestartRunning -and $running.Count -gt 0 -and (Test-Path -LiteralPath $exe)) { Start-Process -FilePath $exe -WorkingDirectory $release -WindowStyle Hidden }
        throw
    }
    Write-Host "Built and verified: $exe"
}
finally { if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue } }
if ($RestartRunning -and $running.Count -gt 0) { Start-Process -FilePath $exe -WorkingDirectory $release -WindowStyle Hidden; Write-Host 'Restarted the newly built LyricBridge.' }
