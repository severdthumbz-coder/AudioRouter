<#
  AudioRouter - desktop build.
  Publishes a self-contained single-file win-x64 build, stamps it with the
  version from version.json, and zips exe + BrowserExtension to ..\..\archives
  as "AudioRouter v<version>.zip" (the file publish-release.ps1 uploads).

    ./build.ps1               build + zip
    ./build.ps1 -BumpBuild    increment "build" in version.json first
    ./build.ps1 -Clean        wipe bin/obj/publish first
    ./build.ps1 -Run          start the exe when done
#>
[CmdletBinding()]
param([switch]$BumpBuild, [switch]$Clean, [switch]$Run)

$ErrorActionPreference = 'Stop'
$ScriptVersion = 'build 1.1'
Set-Location -Path $PSScriptRoot

function Write-Stage([string]$t) { Write-Host "`n==> $t" -ForegroundColor Cyan }
function Fail([string]$m) { Write-Host "`n[ERROR] $m" -ForegroundColor Red; exit 1 }

$Project = 'AudioRouter.csproj'
$PublishDir = Join-Path $PSScriptRoot 'publish'

Write-Stage 'Checking the toolchain'
Write-Host "  Build script    : $ScriptVersion"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail 'The .NET SDK was not found on PATH. Install the .NET 8 SDK (or newer) from https://dot.net'
}
$sdk = (& dotnet --version).Trim()
Write-Host "  .NET SDK        : $sdk"
if ([int]($sdk.Split('.')[0]) -lt 8) { Fail ".NET SDK $sdk is too old; AudioRouter needs 8.0 or newer." }
if (-not (Test-Path $Project)) { Fail "$Project not found. Run this script from the project folder." }
if (-not (Test-Path 'Assets\AudioRouter.ico')) { Fail 'Assets\AudioRouter.ico is missing (application icon).' }

# ---- version ------------------------------------------------------------- #
if (-not (Test-Path 'version.json')) { Fail 'version.json not found.' }
$v = Get-Content 'version.json' -Raw | ConvertFrom-Json
if ($BumpBuild) {
    $v.build = [int]$v.build + 1
    ($v | ConvertTo-Json) | Set-Content 'version.json' -Encoding UTF8
    Write-Host "  Build bumped    : $($v.build)"
}
$version = "$($v.major).$($v.minor).$($v.patch).$($v.build)"
Write-Host "  Version         : $version"

# ---- changelog reminder (About tab) --------------------------------------- #
# Warns only; the build still runs. changelog.json allows comments, so match the text instead of parsing it.
if (Test-Path 'changelog.json') {
    $log = Get-Content 'changelog.json' -Raw
    if ($log -notmatch ('"version"\s*:\s*"' + [regex]::Escape($version) + '"')) {
        Write-Host "  [WARNING] changelog.json has no entry for $version. Add one at the top so the About tab lists this build." -ForegroundColor Yellow
    }
    else { Write-Host "  Changelog       : entry found for $version" }
}
else { Write-Host '  [WARNING] changelog.json not found; the About tab will show no build history.' -ForegroundColor Yellow }

if ($Clean) {
    Write-Stage 'Cleaning'
    foreach ($d in 'bin', 'obj', 'publish') { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }
}
elseif (Test-Path $PublishDir) {
    Remove-Item $PublishDir -Recurse -Force      # never ship stale files in the zip
}

# ---- publish --------------------------------------------------------------- #
Write-Stage 'Publishing (win-x64, self-contained, single file)'
$old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
& dotnet publish $Project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    "-p:Version=$version" -o $PublishDir | Out-Host
$code = $LASTEXITCODE
$ErrorActionPreference = $old
if ($code -ne 0) { Fail 'dotnet publish failed. See the errors above.' }

$builtExe = Join-Path $PublishDir 'AudioRouter.exe'
if (-not (Test-Path $builtExe)) { Fail "Publish reported success but $builtExe is missing." }
# Version-stamped file name, e.g. "AudioRouter v1.0.0.1.exe" (config.json stays beside it regardless of the name).
$exe = Join-Path $PublishDir "AudioRouter v$version.exe"
Rename-Item -Path $builtExe -NewName (Split-Path $exe -Leaf)
if (-not (Test-Path (Join-Path $PublishDir 'BrowserExtension\manifest.json'))) {
    Fail 'BrowserExtension folder was not copied to the publish output.'
}
Write-Host ("  Exe             : {0} ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB)) -ForegroundColor Green

# ---- zip ------------------------------------------------------------------- #
Write-Stage 'Archiving'
$archiveDir = Join-Path $PSScriptRoot '..\..\archives'
New-Item -ItemType Directory -Path $archiveDir -Force | Out-Null
$archiveDir = (Resolve-Path $archiveDir).Path
$zip = Join-Path $archiveDir "AudioRouter v$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $PublishDir '*') -DestinationPath $zip
Write-Host "  Zip             : $zip" -ForegroundColor Green

Write-Host ''
Write-Host "  Next: publish-release.bat push   (commits, pushes, waits for CI, publishes)" -ForegroundColor Yellow

if ($Run) { Start-Process $exe }
Write-Host "`nDone." -ForegroundColor Cyan
