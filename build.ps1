[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root
$brand = 'YaskawaWeldCountChecker'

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
    Write-Host '[1/3] Running automated tests...'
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
    Write-Host '[1/3] Tests skipped (-SkipTests).'
}

Write-Host '[2/3] Publishing self-contained single-file win-x64 exe...'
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

$exe = Join-Path $publishDir "$brand.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "Publish did not produce $brand.exe" }

$version = '1.0.0'
Write-Host '[3/3] Updating release executables...'
$releaseDir = Join-Path $root 'release'
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
$releaseExe = Join-Path $releaseDir "$brand.exe"
$versionedExe = Join-Path $releaseDir "$brand-v$version-win-x64.exe"
Copy-Item -LiteralPath $exe -Destination $versionedExe -Force
try {
    Copy-Item -LiteralPath $exe -Destination $releaseExe -Force -ErrorAction Stop
}
catch {
    Write-Warning "release\$brand.exe is in use by an open old window; the versioned exe was updated instead: $versionedExe"
    $releaseExe = $versionedExe
}
$hash = Get-FileHash -LiteralPath $releaseExe -Algorithm SHA256

Write-Host ''
Write-Host "Release exe : $releaseExe"
Write-Host ("Size        : {0:N1} MB" -f ((Get-Item -LiteralPath $releaseExe).Length / 1MB))
Write-Host "SHA-256     : $($hash.Hash)"
