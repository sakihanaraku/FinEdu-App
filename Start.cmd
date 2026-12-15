@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "PY=.venv\Scripts\python.exe"
set "APP=desktop\bin\Release\net8.0-windows\FinEduApp.exe"
if not exist "%PY%" (
    where py >nul 2>&1
    if errorlevel 1 (
        python -m venv .venv || goto fail
    ) else (
        py -3 -m venv .venv || goto fail
    )
)
"%PY%" -E -s -c "import sys; assert sys.version_info >= (3,11)" || goto fail
"%PY%" -E -s -c "import backend.api, uvicorn" >nul 2>&1
if errorlevel 1 (
    "%PY%" -m pip install -r backend\requirements.txt || goto fail
)
if not exist "%APP%" (
    if exist ".tools\sdk\dotnet.exe" (
        .tools\sdk\dotnet.exe build desktop\FinEduApp.csproj -c Release || goto fail
    ) else (
        dotnet build desktop\FinEduApp.csproj -c Release || goto fail
    )
)
start "" "%APP%" || goto fail
popd
exit /b 0
:fail
echo FinEduApp setup failed. Check Python 3.11+, .NET 8 SDK and README.md.
popd
pause
exit /b 1
