@echo off
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1

set "PY=.venv\Scripts\python.exe"
set "APP=desktop\bin\Release\net8.0-windows\FinEduApp.exe"
rem Prefer the local C account service. The Python verifier remains a safe
rem compatibility fallback if an old machine lacks the C helper.
set "FINEDU_LOCAL_C_AUTH=1"
set "FINEDU_NO_PAUSE=1"
rem Keep the judge/demo data self-contained and writable. The account database
rem is still SQLite (account.sqlite3); account.json is only the legacy seed
rem used when that SQLite file is created for the first time.
set "LOCALAPPDATA=%~dp0.runtime\localappdata"
if not exist "%LOCALAPPDATA%\FinEduApp" mkdir "%LOCALAPPDATA%\FinEduApp" >nul 2>&1
if not exist "%LOCALAPPDATA%\FinEduApp" (
    echo [ERROR] Cannot create writable demo data directory: "%LOCALAPPDATA%\FinEduApp"
    goto fail
)

rem --- 1. Find a working Python 3.11+ interpreter. Prefer `python`; fall back to `py -3`. ---
call :find_python
if not defined BASE goto no_python

rem --- 2. Reuse the virtual environment, or rebuild it when missing/broken. ---
if exist "%PY%" (
    "%PY%" -E -s -c "import sys; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)" >nul 2>&1
    if errorlevel 1 (
        echo Existing .venv is broken or older than Python 3.11. Rebuilding .venv ...
        rmdir /s /q ".venv" >nul 2>&1
        if exist ".venv" goto bad_venv
    )
)
if not exist "%PY%" (
    echo Creating a Python virtual environment in .venv ...
    %BASE% -m venv .venv
    if errorlevel 1 goto venv_failed
    "%PY%" -E -s -c "import sys; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)" >nul 2>&1
    if errorlevel 1 goto venv_failed
)

rem --- 3. Install Python dependencies when the backend or uvicorn cannot be imported. ---
"%PY%" -E -s -c "import backend.api, uvicorn" >nul 2>&1
if not errorlevel 1 goto deps_ready
echo Installing Python dependencies from backend\requirements.txt ...
"%PY%" -E -s -m pip --version >nul 2>&1
if errorlevel 1 "%PY%" -E -s -m ensurepip --upgrade >nul 2>&1
"%PY%" -E -s -m pip install --disable-pip-version-check -r backend\requirements.txt
if errorlevel 1 goto pip_failed
"%PY%" -E -s -c "import backend.api, uvicorn" >nul 2>&1
if errorlevel 1 goto pip_failed

:deps_ready
rem --- 4. Build the desktop app when the Release executable is missing, and ---
rem ---    run an incremental build on every start so source changes are picked up. ---
set "DOTNET=dotnet"
set "SAVED_TEMP=%TEMP%"
set "SAVED_TMP=%TMP%"
if exist ".tools\sdk\dotnet.exe" (
    set "DOTNET=.tools\sdk\dotnet.exe"
    set "DOTNET_CLI_HOME=%~dp0.tools\home"
    set "NUGET_PACKAGES=%~dp0.tools\nuget\packages"
    set "NUGET_HTTP_CACHE_PATH=%~dp0.tools\nuget\http-cache"
    set "NUGET_SCRATCH=%~dp0.tools\nuget\scratch"
    set "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
    set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
    set "DOTNET_NOLOGO=1"
    if not exist "%~dp0.tools\home" mkdir "%~dp0.tools\home" >nul 2>&1
    if not exist "%~dp0.tools\nuget\packages" mkdir "%~dp0.tools\nuget\packages" >nul 2>&1
    if not exist "%~dp0.tools\nuget\http-cache" mkdir "%~dp0.tools\nuget\http-cache" >nul 2>&1
    if not exist "%~dp0.tools\nuget\scratch" mkdir "%~dp0.tools\nuget\scratch" >nul 2>&1
    if not exist "%~dp0.tools\temp" mkdir "%~dp0.tools\temp" >nul 2>&1
    set "TEMP=%~dp0.tools\temp"
    set "TMP=%~dp0.tools\temp"
)
if exist "%APP%" goto incremental_build
echo Building desktop\FinEduApp.csproj ^(Release^) ...
"%DOTNET%" build desktop\FinEduApp.csproj -c Release
if errorlevel 1 goto build_failed
if not exist "%APP%" goto build_failed
goto app_ready

:incremental_build
rem --- Incremental build picks up desktop source changes; if dotnet/SDK is ---
rem --- unavailable or the exe is locked by a running instance, keep the ---
rem --- existing executable so Start.cmd still launches. ---
"%DOTNET%" build desktop\FinEduApp.csproj -c Release --nologo -v:quiet >nul 2>&1
if exist "%APP%" goto app_ready
goto build_failed

:app_ready
set "TEMP=%SAVED_TEMP%"
set "TMP=%SAVED_TMP%"
rem --- 5. Warn early when the .NET 8 Desktop Runtime cannot be found. ---
call :check_runtime

echo Starting FinEdu demo...
rem A low-integrity build directory can mark the executable as Low integrity, which caps
rem the child process token at Low IL and breaks ShellExecute of explorer.exe.
icacls "%APP%" /setintegritylevel Medium >nul 2>&1
start "" /D "%~dp0" "%APP%"
popd
exit /b 0

:find_python
set "BASE="
python -E -s -c "import sys, venv, ensurepip; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)" >nul 2>&1
if not errorlevel 1 (
    set "BASE=python"
    exit /b 0
)
py -3 -E -s -c "import sys, venv, ensurepip; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)" >nul 2>&1
if not errorlevel 1 (
    set "BASE=py -3"
    exit /b 0
)
if exist "%PY%" (
    "%PY%" -E -s -c "import sys; raise SystemExit(0 if sys.version_info >= (3, 11) else 1)" >nul 2>&1
    if not errorlevel 1 (
        set "BASE=%PY%"
        exit /b 0
    )
)
exit /b 1

:check_runtime
set "PF86=%ProgramFiles(x86)%"
dir /b /ad "%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\8.*" >nul 2>&1
if not errorlevel 1 exit /b 0
dir /b /ad "%PF86%\dotnet\shared\Microsoft.WindowsDesktop.App\8.*" >nul 2>&1
if not errorlevel 1 exit /b 0
where dotnet >nul 2>&1
if not errorlevel 1 (
    dotnet --list-runtimes 2>nul | findstr /C:"Microsoft.WindowsDesktop.App 8." >nul
    if not errorlevel 1 exit /b 0
)
echo Warning: .NET 8 Desktop Runtime was not detected. If the window does not appear,
echo install the .NET 8 Desktop Runtime (see README.md) and run Start.cmd again.
exit /b 0

:no_python
echo [ERROR] No usable Python 3.11+ interpreter was found.
echo         Install Python 3.11+ with venv and pip, make sure `python` or `py -3` works,
echo         then run Start.cmd again.
goto fail

:bad_venv
echo [ERROR] The broken .venv folder could not be removed. Close programs using it and run:
echo         rmdir /s /q .venv
echo         then run Start.cmd again.
goto fail

:venv_failed
echo [ERROR] Failed to create a working Python virtual environment in .venv.
echo         Check the Python installation (venv/ensurepip), then run Start.cmd again.
goto fail

:pip_failed
echo [ERROR] Failed to install Python dependencies. Check network access and pip, then run:
echo         "%PY%" -m pip install -r backend\requirements.txt
goto fail

:build_failed
echo [ERROR] Failed to build the desktop app. Install the .NET 8 SDK, or an SDK able to
echo         target net8.0-windows, or place dotnet.exe under .tools\sdk\, then retry.
goto fail

:fail
echo FinEdu setup failed. Read the messages above and README.md.
popd
pause
exit /b 1
