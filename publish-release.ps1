<#
  publish-release.ps1 -- Publish a GitHub Release for AudioRouter, but only when
  GitHub Actions CI is green for the commit being released.

  Order of operations:
    1. gh installed + authenticated; inside a git repo.
    2. HEAD must be pushed (CI can only run on commits GitHub has).
    3. CI gate: every workflow run for HEAD must have finished with success
       (skipped/neutral are fine). In progress -> fail, or poll with -WaitForCi.
       No runs at all -> fail (a missing CI is not a green CI).
    4. version.json -> tag vX.Y.Z.B ; locate "AudioRouter vX.Y.Z.B.zip".
    5. gh release create (or upload --clobber with -Force).

  With -Push, step 2 is done for you first: git init + origin (first run only), git add -A,
  git commit, git push. -Push also waits for CI (as -WaitForCi).

    ./publish-release.ps1                 gate + publish
    ./publish-release.ps1 -WaitForCi      poll until CI finishes (default 20 min)
    ./publish-release.ps1 -CheckOnly      only report CI status
    ./publish-release.ps1 -Build          run build.ps1 -BumpBuild first
    ./publish-release.ps1 -SkipCiCheck    bypass the gate
    ./publish-release.ps1 -Push -Message "Add About tab"   commit + push, wait for CI, publish
    ./publish-release.ps1 -Push -CheckOnly                  commit + push, wait for CI, publish nothing
  Without -Push it never commits or pushes anything.
#>
[CmdletBinding()]
param(
    [switch]$Build, [switch]$Draft, [switch]$Prerelease, [switch]$Force,
    [string]$Repo, [string]$Target,
    [switch]$WaitForCi, [int]$CiTimeoutMinutes = 20,
    [switch]$CheckOnly, [switch]$SkipCiCheck,
    [switch]$Push, [string]$Message,
    [string]$RemoteUrl = 'https://github.com/severdthumbz-coder/AudioRouter.git',
    [string]$Branch = 'main'
)

$ErrorActionPreference = 'Stop'
$ScriptVersion = 'publish-release 1.1 (CI-gated, -Push)'
Set-Location -Path $PSScriptRoot

function Write-Stage([string]$t) { Write-Host "`n==> $t" -ForegroundColor Cyan }
function Fail([string]$m) { Write-Host "`n[ERROR] $m" -ForegroundColor Red; exit 1 }

# Run a native command with stderr tolerated; returns stdout text, sets $script:LastExit.
function Invoke-Native([string]$exe, [string[]]$arguments) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $out = & $exe @arguments 2>&1 | Out-String } finally { $ErrorActionPreference = $old }
    $script:LastExit = $LASTEXITCODE
    return $out
}

Write-Stage 'AudioRouter release publisher'
Write-Host "  $ScriptVersion"

# --- 1. tools --------------------------------------------------------------- #
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    Fail "GitHub CLI (gh) not found. Install from https://cli.github.com/ (winget install GitHub.cli), then 'gh auth login'."
}
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Fail 'git was not found on PATH.' }
Invoke-Native gh @('auth', 'status') | Out-Null
if ($script:LastExit -ne 0) { Fail "gh is not authenticated. Run 'gh auth login' and retry." }
Write-Host '  gh              : installed and authenticated'

$repoArgs = @()
if ($Repo) { $repoArgs = @('--repo', $Repo); Write-Host "  Repo            : $Repo" }

# --- 1b. -Push: commit and push the working tree ------------------------------- #
if ($Push) {
    Write-Stage 'Committing and pushing'
    if ($Build) { Fail "Don't combine 'push' with 'build': the build bumps version.json after the push. Run build.bat bump first, then publish-release.bat push." }
    if (-not (Test-Path (Join-Path $PSScriptRoot '.git'))) {
        Write-Host "  No git repo here yet: initialising one on branch '$Branch'"
        Invoke-Native git @('init', '-b', $Branch) | Out-Null
        if ($script:LastExit -ne 0) { Fail 'git init failed (git 2.28 or newer is needed for -b).' }
    }
    $origin = (Invoke-Native git @('remote', 'get-url', 'origin')).Trim()
    if ($script:LastExit -ne 0) {
        Invoke-Native git @('remote', 'add', 'origin', $RemoteUrl) | Out-Null
        if ($script:LastExit -ne 0) { Fail "Could not add remote origin $RemoteUrl" }
        $origin = $RemoteUrl
    }
    Write-Host "  Remote          : $origin"

    $userName = (Invoke-Native git @('config', 'user.name')).Trim()
    $userMail = (Invoke-Native git @('config', 'user.email')).Trim()
    if (-not $userName -or -not $userMail) {
        Fail "git doesn't know who you are yet. Run once:  git config --global user.name ""Your Name""  and  git config --global user.email ""you@example.com"""
    }

    Invoke-Native git @('add', '-A') | Out-Null
    if ($script:LastExit -ne 0) { Fail 'git add -A failed.' }
    $staged = (Invoke-Native git @('diff', '--cached', '--name-only')).Trim()
    if ($staged) {
        if (-not $Message) {
            $pv = Get-Content 'version.json' -Raw | ConvertFrom-Json
            $Message = "AudioRouter $($pv.major).$($pv.minor).$($pv.patch).$($pv.build)"
        }
        $out = Invoke-Native git @('commit', '-m', $Message)
        if ($script:LastExit -ne 0) { Write-Host $out; Fail 'git commit failed (see above).' }
        Write-Host "  Committed       : $Message"
    }
    else { Write-Host '  Nothing new to commit; pushing the current commit.' }

    $cur = (Invoke-Native git @('rev-parse', '--abbrev-ref', 'HEAD')).Trim()
    $out = Invoke-Native git @('push', '-u', 'origin', "HEAD:$cur")
    if ($script:LastExit -ne 0) {
        Write-Host $out
        Fail "git push failed. If GitHub asked for a login, run 'gh auth setup-git' once so git uses your gh sign-in, then retry."
    }
    Write-Host "  Pushed          : $cur -> origin" -ForegroundColor Green
    $WaitForCi = $true      # the run GitHub just queued will not have finished yet
}

# --- 2. commit is pushed ---------------------------------------------------- #
$sha = (Invoke-Native git @('rev-parse', 'HEAD')).Trim()
if ($script:LastExit -ne 0 -or $sha -notmatch '^[0-9a-f]{40}$') { Fail 'Not inside a git repository (git rev-parse HEAD failed).' }
Write-Host "  Commit          : $($sha.Substring(0,10))"

$dirty = (Invoke-Native git @('status', '--porcelain')).Trim()
if ($dirty) {
    Write-Host '  Working tree    : has uncommitted changes (they are NOT in the release commit)' -ForegroundColor Yellow
}
Invoke-Native git @('fetch', '--quiet') | Out-Null
$remoteBranches = (Invoke-Native git @('branch', '-r', '--contains', $sha)).Trim()
if (-not $remoteBranches) {
    Fail "Commit $($sha.Substring(0,10)) is not on GitHub yet. Run 'git push' first; CI can only run on pushed commits."
}

# --- 3. CI gate ------------------------------------------------------------- #
function Get-CiState {
    # Returns @{ State = 'green'|'pending'|'failed'|'none'; Runs = <list> }
    $json = Invoke-Native gh (@('run', 'list', '--commit', $sha, '--limit', '30',
                                '--json', 'name,workflowName,status,conclusion,url') + $repoArgs)
    if ($script:LastExit -ne 0) { Fail "Could not query GitHub Actions: $json" }
    $runs = @()
    $start = $json.IndexOf('['); $end = $json.LastIndexOf(']')
    if ($start -ge 0 -and $end -gt $start) { $runs = @($json.Substring($start, $end - $start + 1) | ConvertFrom-Json) }
    if ($runs.Count -eq 0) { return @{ State = 'none'; Runs = $runs } }

    $bad = @($runs | Where-Object { $_.status -eq 'completed' -and $_.conclusion -notin @('success', 'skipped', 'neutral') })
    if ($bad.Count -gt 0) { return @{ State = 'failed'; Runs = $runs } }
    $pending = @($runs | Where-Object { $_.status -ne 'completed' })
    if ($pending.Count -gt 0) { return @{ State = 'pending'; Runs = $runs } }
    return @{ State = 'green'; Runs = $runs }
}

function Show-Runs($runs) {
    foreach ($r in $runs) {
        $label = if ($r.status -eq 'completed') { $r.conclusion } else { $r.status }
        $color = switch ($label) { 'success' { 'Green' } 'skipped' { 'DarkGray' } 'neutral' { 'DarkGray' }
                                   'in_progress' { 'Yellow' } 'queued' { 'Yellow' } default { 'Red' } }
        Write-Host ("    {0,-12} {1}  {2}" -f $label, $r.workflowName, $r.url) -ForegroundColor $color
    }
}

if ($SkipCiCheck) {
    Write-Stage 'CI check'
    Write-Host '  SKIPPED (-SkipCiCheck). Releasing without a green build.' -ForegroundColor Yellow
}
else {
    Write-Stage 'Checking GitHub Actions CI for this commit'
    $deadline = (Get-Date).AddMinutes($CiTimeoutMinutes)
    while ($true) {
        $ci = Get-CiState
        switch ($ci.State) {
            'green'   { Show-Runs $ci.Runs; Write-Host '  CI is GREEN.' -ForegroundColor Green; break }
            'failed'  { Show-Runs $ci.Runs; Fail 'CI FAILED for this commit. Fix it, push, and let CI go green before releasing.' }
            'none'    {
                if ($WaitForCi -and (Get-Date) -lt $deadline) { Write-Host '  No CI run yet (just pushed?) - waiting...' -ForegroundColor Yellow }
                else { Fail 'No CI runs found for this commit. Check that .github/workflows/ci.yml exists and is pushed (or use -SkipCiCheck).' }
            }
            'pending' {
                Show-Runs $ci.Runs
                if ($WaitForCi -and (Get-Date) -lt $deadline) { Write-Host '  CI still running - waiting...' -ForegroundColor Yellow }
                elseif ($WaitForCi) { Fail "Timed out after $CiTimeoutMinutes minutes waiting for CI." }
                else { Fail "CI is still running. Re-run with -WaitForCi (or 'publish-release.bat wait')." }
            }
        }
        if ($ci.State -eq 'green') { break }
        Start-Sleep -Seconds 15
    }
}
if ($CheckOnly) { Write-Host "`nDone (check only)." -ForegroundColor Cyan; exit 0 }

# --- 4. version, artifacts ---------------------------------------------------- #
if ($Build) {
    Write-Stage 'Building (build.ps1 -BumpBuild)'
    Write-Host '  Note: bumping version.json changes the working tree; commit + push it and let CI pass before publishing.' -ForegroundColor Yellow
    & "$PSScriptRoot\build.ps1" -BumpBuild
    if ($LASTEXITCODE -ne 0) { Fail 'Build failed.' }
}
if (-not (Test-Path 'version.json')) { Fail 'version.json not found (run from the project folder).' }
$v = Get-Content 'version.json' -Raw | ConvertFrom-Json
$version = "$($v.major).$($v.minor).$($v.patch).$($v.build)"
$tag = "v$version"
Write-Host "  Version         : $version  (tag $tag)"

Write-Stage 'Locating artifacts'
$archiveDir = Resolve-Path -Path (Join-Path $PSScriptRoot '..\..\archives') -ErrorAction SilentlyContinue
$zip = $null
if ($archiveDir) {
    $exact = Join-Path $archiveDir.Path "AudioRouter v$version.zip"
    if (Test-Path $exact) { $zip = $exact }
}
if (-not $zip) { Fail "Archive 'AudioRouter v$version.zip' not found in ..\..\archives. Run build.bat first (or use 'build')." }
Write-Host "  Desktop zip     : $zip"

# --- 5. release --------------------------------------------------------------- #
Write-Stage "Publishing release $tag"
Invoke-Native gh (@('release', 'view', $tag) + $repoArgs) | Out-Null
$exists = ($script:LastExit -eq 0)

if ($exists) {
    if (-not $Force) { Fail "A release for $tag already exists. Use -Force to overwrite its assets, or bump the build number." }
    & gh release upload $tag $zip --clobber @repoArgs
    if ($LASTEXITCODE -ne 0) { Fail 'Uploading to the existing release failed.' }
}
else {
    $flags = @('--title', "AudioRouter $version", '--generate-notes')
    if ($Draft)      { $flags += '--draft' }
    if ($Prerelease) { $flags += '--prerelease' }
    # Pin the tag to the exact commit CI validated.
    $flags += @('--target', $(if ($Target) { $Target } else { $sha }))
    & gh release create $tag $zip @flags @repoArgs
    if ($LASTEXITCODE -ne 0) { Fail 'Creating the release failed.' }
}

Write-Stage 'Done'
Write-Host "  Published $tag ($(Split-Path $zip -Leaf))" -ForegroundColor Green
Write-Host "  Open it with: gh release view $tag --web"
