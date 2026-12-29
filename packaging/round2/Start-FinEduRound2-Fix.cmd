@echo off
rem FinEdu Round 2 standalone launcher.
rem This folder is self-contained: FinEduApp.exe + backend\ + .venv\ + app-meta.json.
rem Demo data stays under this folder's .runtime\localappdata (never the real user profile).
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1

set "LOCALAPPDATA=%~dp0.runtime\localappdata"
if not exist "%LOCALAPPDATA%\FinEduApp" mkdir "%LOCALAPPDATA%\FinEduApp" >nul 2>&1
if not exist "%LOCALAPPDATA%\FinEduApp" (
    echo [ERROR] Cannot create the isolated demo data directory: "%LOCALAPPDATA%\FinEduApp"
    popd
    exit /b 1
)
rem Keep the demo/verification environment away from real credentials or online services.
rem (The optional C account helper is not bundled; the backend uses its Python verifier.)
set "FINEDU_NO_PAUSE=1"

if not exist "%~dp0.venv\Scripts\python.exe" (
    echo [ERROR] Missing bundled Python environment: "%~dp0.venv\Scripts\python.exe"
    popd
    exit /b 1
)
if not exist "%~dp0backend\__main__.py" (
    echo [ERROR] Missing bundled backend: "%~dp0backend\__main__.py"
    popd
    exit /b 1
)
if not exist "%~dp0FinEduApp.exe" (
    echo [ERROR] Missing desktop executable: "%~dp0FinEduApp.exe"
    popd
    exit /b 1
)
start "" /D "%~dp0" "%~dp0FinEduApp.exe"
popd
exit /b 0
