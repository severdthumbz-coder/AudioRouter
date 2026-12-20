@echo off
REM ============================================================================
REM  AudioRouter - desktop build (batch wrapper over build.ps1)
REM
REM    build.bat              Release single-file .exe, zipped to ..\..\archives
REM    build.bat bump         Increment the build number in version.json first
REM    build.bat clean        Delete bin/obj/publish first
REM    build.bat run          Launch the built exe afterwards
REM
REM  Flags may be combined in any order.
REM ============================================================================
setlocal EnableDelayedExpansion
pushd "%~dp0"

set "PS_ARGS="
:parse
if "%~1"=="" goto run
if /i "%~1"=="bump"  set "PS_ARGS=!PS_ARGS! -BumpBuild"
if /i "%~1"=="clean" set "PS_ARGS=!PS_ARGS! -Clean"
if /i "%~1"=="run"   set "PS_ARGS=!PS_ARGS! -Run"
shift
goto parse

:run
where pwsh >nul 2>&1
if %errorlevel%==0 (set "PWSH=pwsh") else (set "PWSH=powershell")
echo Running: !PWSH! build.ps1!PS_ARGS!
!PWSH! -NoProfile -ExecutionPolicy Bypass -File "build.ps1"!PS_ARGS!
set "EXITCODE=!errorlevel!"
popd
endlocal & exit /b %EXITCODE%
