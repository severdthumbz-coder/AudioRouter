@echo off
REM ============================================================================
REM  AudioRouter - publish a GitHub Release (batch wrapper)
REM
REM  Verifies GitHub Actions CI is GREEN for the current commit, then creates a
REM  Release tagged from version.json and uploads the desktop zip.
REM
REM  Prerequisites: GitHub CLI (gh) installed and `gh auth login` done once.
REM  Without "push" the commit must already be pushed.
REM
REM    publish-release.bat push           git add/commit/push, wait for CI, publish
REM    publish-release.bat push ci        git add/commit/push, wait for CI, publish nothing
REM    publish-release.bat push "msg=Add About tab"   same, with your commit message
REM    publish-release.bat                check CI (must already be green), publish
REM    publish-release.bat wait           wait for a running CI to finish first
REM    publish-release.bat build          build the zip first (build.ps1 -BumpBuild)
REM    publish-release.bat ci             ONLY check CI, publish nothing
REM    publish-release.bat skipci         bypass the CI gate (not recommended)
REM    publish-release.bat draft | prerelease | force
REM    publish-release.bat repo=me/AudioRouter   target=main
REM ============================================================================
setlocal EnableDelayedExpansion
pushd "%~dp0"

set "PS_ARGS="
:parse
if "%~1"=="" goto run
if /i "%~1"=="build"      set "PS_ARGS=!PS_ARGS! -Build"
if /i "%~1"=="wait"       set "PS_ARGS=!PS_ARGS! -WaitForCi"
if /i "%~1"=="ci"         set "PS_ARGS=!PS_ARGS! -CheckOnly"
if /i "%~1"=="skipci"     set "PS_ARGS=!PS_ARGS! -SkipCiCheck"
if /i "%~1"=="draft"      set "PS_ARGS=!PS_ARGS! -Draft"
if /i "%~1"=="prerelease" set "PS_ARGS=!PS_ARGS! -Prerelease"
if /i "%~1"=="force"      set "PS_ARGS=!PS_ARGS! -Force"
if /i "%~1"=="push"       set "PS_ARGS=!PS_ARGS! -Push"
for /f "tokens=1,2 delims==" %%a in ("%~1") do (
    if /i "%%a"=="repo"   set "PS_ARGS=!PS_ARGS! -Repo %%b"
    if /i "%%a"=="target" set "PS_ARGS=!PS_ARGS! -Target %%b"
)
for /f "tokens=1,* delims==" %%a in ("%~1") do (
    if /i "%%a"=="msg"    set "PS_ARGS=!PS_ARGS! -Message "%%b""
)
shift
goto parse

:run
where pwsh >nul 2>&1
if %errorlevel%==0 (set "PWSH=pwsh") else (set "PWSH=powershell")
echo Running: !PWSH! publish-release.ps1!PS_ARGS!
!PWSH! -NoProfile -ExecutionPolicy Bypass -File "publish-release.ps1"!PS_ARGS!
set "EXITCODE=!errorlevel!"
popd
endlocal & exit /b %EXITCODE%
