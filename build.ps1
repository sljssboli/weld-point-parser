[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root

# Keep SDK/NuGet caches inside the repository so the build also works offline and
# under a restricted profile.
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet'
$env:NUGET_PACKAGES = Join-Path $root '.nuget\packages'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

function Invoke-Dotnet {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet failed (exit $LASTEXITCODE): dotnet $($Arguments -join ' ')"
    }
}

if (-not $SkipTests) {
    Write-Host '[1/4] Running automated tests...'
    # Some managed Windows profiles deny child processes creating extraction folders
    # directly under %TEMP%. Keep the test process's temp folder inside the workspace.
    $testTemp = Join-Path $root '.test-tmp\temp'
    New-Item -ItemType Directory -Force -Path $testTemp | Out-Null
    $previousTemp = $env:TEMP
    $previousTmp = $env:TMP
    try {
        $env:TEMP = $testTemp
        $env:TMP = $testTemp
        Invoke-Dotnet -Arguments @('run', '--project', 'src\WeldPointChecker.Tests\WeldPointChecker.Tests.csproj', '-c', 'Release', '-v', 'minimal')
    }
    finally {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
    }
}
else {
    Write-Host '[1/4] Tests skipped (-SkipTests).'
}

Write-Host '[2/4] Publishing self-contained single-file win-x64 exe...'
$publishDir = Join-Path $root 'build\publish-win-x64'
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
Invoke-Dotnet -Arguments @(
    'publish', 'src\WeldPointChecker.App\WeldPointChecker.App.csproj',
    '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:PublishReadyToRun=false',
    '-o', $publishDir, '-v', 'minimal'
)

$exe = Join-Path $publishDir 'WeldPointChecker.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw 'Publish did not produce WeldPointChecker.exe' }

$version = '1.3.0'
Write-Host '[3/4] Updating release executables...'
$releaseDir = Join-Path $root 'release'
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$releaseExe = Join-Path $releaseDir 'WeldPointChecker.exe'
$versionedExe = Join-Path $releaseDir "WeldPointChecker-v$version-win-x64.exe"
Copy-Item -LiteralPath $exe -Destination $versionedExe -Force
try {
    Copy-Item -LiteralPath $exe -Destination $releaseExe -Force -ErrorAction Stop
}
catch {
    Write-Warning "release\WeldPointChecker.exe is in use by an open old window; the versioned exe was updated instead: $versionedExe"
    $releaseExe = $versionedExe
}
$launcher = Join-Path $root 'tools\解除网络锁定并启动.cmd'
Copy-Item -LiteralPath $launcher -Destination (Join-Path $releaseDir '解除网络锁定并启动.cmd') -Force

Write-Host '[4/4] Building portable distribution zip...'
$packageName = "WeldPointChecker-v$version-win-x64"
$stageRoot = Join-Path $root 'build\package'
$stage = Join-Path $stageRoot $packageName
if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item -LiteralPath $exe -Destination (Join-Path $stage 'WeldPointChecker.exe')
Copy-Item -LiteralPath (Join-Path $root 'docs\使用说明.txt') -Destination (Join-Path $stage '使用说明.txt')
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt') -Destination (Join-Path $stage 'THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath $launcher -Destination (Join-Path $stage '解除网络锁定并启动.cmd')
$zipPath = Join-Path $releaseDir "$packageName.zip"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal

$hash = Get-FileHash -LiteralPath $releaseExe -Algorithm SHA256
$zipHash = Get-FileHash -LiteralPath $zipPath -Algorithm SHA256
Write-Host ''
Write-Host "Release exe : $releaseExe"
Write-Host ("Size        : {0:N1} MB" -f ((Get-Item -LiteralPath $releaseExe).Length / 1MB))
Write-Host "SHA-256     : $($hash.Hash)"
Write-Host "Zip         : $zipPath"
Write-Host "Zip SHA-256 : $($zipHash.Hash)"
