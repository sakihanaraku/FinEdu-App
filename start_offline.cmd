@echo off
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1

rem Offline-only judge/demo entry point. The backend will not probe or use the
rem remote authority; login is forced to the local offline grant and all
rem inference stays in the local C/llama.cpp worker.
set "FINEDU_OFFLINE_ONLY=1"
set "FINEDU_LOCAL_C_AUTH=1"
set "FINEDU_NO_PAUSE=1"

call "%~dp0Start.cmd"
set "RC=%ERRORLEVEL%"
popd
exit /b %RC%
