@echo off
rem Optional FinEdu Round 2 Fix launcher: reuse the sibling Final acceptance profile.
rem This launcher never creates or falls back to a different data directory.
rem It starts only this folder's Fix program and only sets LOCALAPPDATA for that process tree.
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1

set "SHARED_PROFILE=%~dp0..\FinEduRound2-Final\.runtime\localappdata"
set "SHARED_APP=%SHARED_PROFILE%\FinEduApp"

echo ============================================================
echo FinEdu Round 2 Fix - Existing acceptance data (optional)
echo ============================================================
echo STOP before continuing:
echo  * Fully exit the OLD FinEduRound2-Final, INCLUDING its tray icon.
echo    Also exit any running Fix instance, including its tray icon.
echo    Do not run the old and Fix versions at the same time.
echo  * This launcher starts the NEW program in THIS folder with:
echo      LOCALAPPDATA="%SHARED_PROFILE%"
echo  * The old and Fix versions will SHARE THE SAME DATA DIRECTORY.
echo    Never use both versions simultaneously and do not delete either package
echo    while you still need that shared acceptance data.
echo  * Rollback: fully exit Fix (including tray), then run the old
echo    Start-FinEduRound2-Final.cmd. It reads the same shared directory.
echo    For a separate fresh Fix profile, use Start-FinEduRound2-Fix.cmd instead.
echo ============================================================

if not exist "%SHARED_APP%\" goto missing_existing
if not exist "%~dp0FinEduApp.exe" goto missing_fix
if not exist "%~dp0backend\__main__.py" goto missing_fix
if not exist "%~dp0.venv\Scripts\python.exe" goto missing_fix

rem Fail closed when an old or Fix instance is still running, including one minimized to tray.
rem FinEduApp is the process name for both packages. Never stop or unlock another process here.
set "READY_PAUSED="
call :check_running
if errorlevel 2 goto process_check_failed
if errorlevel 1 goto already_running

if /I not "%FINEDU_NO_PAUSE%"=="1" (
    pause
    set "READY_PAUSED=1"
)

rem The user can launch Old or Fix while this window waits at pause. Check again after
rem that wait and, when clear, go straight to start with no further pause or prompt.
call :check_running
if errorlevel 2 goto process_check_failed
if errorlevel 1 goto already_running

rem No mkdir here. The pre-existing Final profile must be reused exactly as-is.
set "LOCALAPPDATA=%SHARED_PROFILE%"
set "FINEDU_NO_PAUSE=1"
start "" /D "%~dp0" "%~dp0FinEduApp.exe"
popd
exit /b 0

:missing_existing
echo [ERROR] Existing Final shared data was NOT found:
echo         "%SHARED_APP%"
echo [ERROR] Stopped. Nothing was created and no other profile was tried.
echo         First run and sign in with the old FinEduRound2-Final package if needed.
if /I not "%FINEDU_NO_PAUSE%"=="1" pause
popd
exit /b 2

:missing_fix
echo [ERROR] This Fix package is incomplete; its desktop, backend or Python is missing.
echo [ERROR] Stopped without starting anything.
if /I not "%FINEDU_NO_PAUSE%"=="1" pause
popd
exit /b 3

:check_running
powershell.exe -NoLogo -NoProfile -NonInteractive -Command "if (@(Get-Process -Name 'FinEduApp' -ErrorAction SilentlyContinue).Count -gt 0) { exit 1 }; exit 0" >nul 2>&1
set "PROCESS_CHECK=%ERRORLEVEL%"
if "%PROCESS_CHECK%"=="0" exit /b 0
if "%PROCESS_CHECK%"=="1" exit /b 1
exit /b 2

:already_running
echo [ERROR] One or more FinEduApp processes are already running.
echo         This includes a FinEduRound2-Final or Fix window minimized to the tray.
echo [ERROR] Fully exit ALL FinEduApp instances, including their tray icons, then retry.
echo [ERROR] Stopped. No process was ended; nothing was launched or opened.
if /I not "%FINEDU_NO_PAUSE%"=="1" if not defined READY_PAUSED pause
popd
exit /b 4

:process_check_failed
echo [ERROR] Could not verify whether a FinEduApp process is already running.
echo [ERROR] Stopped as a precaution. No process was ended; nothing was launched or opened.
if /I not "%FINEDU_NO_PAUSE%"=="1" if not defined READY_PAUSED pause
popd
exit /b 5
