@echo off
setlocal EnableExtensions

rem FinEdu unified server launcher (authority service + sharing platform).
rem Double-click to start with fixed defaults; everything lives under .\sqlite:
rem   sqlite\authority.sqlite3      authority database
rem   sqlite\signing-key.json      Ed25519 signing key (created on first run)
rem   sqlite\sharing-root\sharing  published sharing files
rem The admin token is kept in the database as a salted SHA-256 hash only; on the
rem first start a random token is generated and printed once in this window.
rem
rem Optional options (passed through to the server unless noted):
rem   --port N        listen port (default 8787)
rem   --host ADDR     bind address (default 127.0.0.1)
rem   --data DIR      launcher option: data directory (default: server-c\sqlite)
rem   --admin TOKEN   launcher option: override admin token
rem   --db PATH --key PATH --root PATH --issuer NAME

set "HERE=%~dp0"
set "EXE=%HERE%build\finedu_server_c.exe"
set "BUILD=%HERE%build.ps1"
set "DATA=%HERE%sqlite"
set "DB="
set "KEY="
set "ROOT="
set "ADMIN_ARG="
set "PASS="

:parse
if "%~1"=="" goto parsed
if /i "%~1"=="--help" goto help
if /i "%~1"=="-h" goto help
if /i "%~1"=="--data" (
    if "%~2"=="" (
        echo error: --data requires a value
        exit /b 2
    )
    set "DATA=%~2"
    shift
    shift
    goto parse
)
if /i "%~1"=="--db" (
    if "%~2"=="" (
        echo error: --db requires a value
        exit /b 2
    )
    set "DB=%~2"
    shift
    shift
    goto parse
)
if /i "%~1"=="--key" (
    if "%~2"=="" (
        echo error: --key requires a value
        exit /b 2
    )
    set "KEY=%~2"
    shift
    shift
    goto parse
)
if /i "%~1"=="--root" (
    if "%~2"=="" (
        echo error: --root requires a value
        exit /b 2
    )
    set "ROOT=%~2"
    shift
    shift
    goto parse
)
if /i "%~1"=="--admin" (
    if "%~2"=="" (
        echo error: --admin requires a value
        exit /b 2
    )
    set "ADMIN_ARG=%~2"
    shift
    shift
    goto parse
)
set "PASS=%PASS% "%~1""
shift
goto parse
:parsed

if not exist "%EXE%" (
    echo Building FinEdu unified server...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%BUILD%"
    if errorlevel 1 (
        echo error: build failed
        exit /b 1
    )
    if not exist "%EXE%" (
        echo error: build output missing: "%EXE%"
        exit /b 1
    )
)

if not exist "%DATA%" mkdir "%DATA%"
if errorlevel 1 (
    echo error: cannot create data directory: "%DATA%"
    exit /b 1
)
if not defined DB set "DB=%DATA%\authority.sqlite3"
if not defined KEY set "KEY=%DATA%\signing-key.json"
if not defined ROOT set "ROOT=%DATA%\sharing-root"
if not exist "%KEY%" (
    echo Generating signing key: "%KEY%"
    "%EXE%" keygen --out "%KEY%"
    if errorlevel 1 (
        echo error: keygen failed
        exit /b 1
    )
)

rem --admin rotates the token stored (as a salted hash) in the database; it is
rem never written to a file and does not need to be repeated on later starts.
if defined ADMIN_ARG (
    "%EXE%" admin-token --db "%DB%" --token "%ADMIN_ARG%" >nul
    if errorlevel 1 (
        echo error: admin token rejected ^(needs at least 16 characters^) or database unavailable
        exit /b 1
    )
    echo Admin token updated in the database ^(hash only^).
)

echo.
echo Starting FinEdu unified server...
"%EXE%" serve%PASS% --db "%DB%" --key "%KEY%" --root "%ROOT%"
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" echo Server exited with code %RC%.
if not defined FINEDU_NO_PAUSE pause
exit /b %RC%

:help
echo FinEdu unified server launcher (authority service + sharing platform)
echo.
echo Usage: start-server.bat [options]
echo Double-click (or run without options) to start with fixed defaults.
echo.
echo Default data directory: %HERE%sqlite
echo   authority.sqlite3      authority database
echo   signing-key.json       signing key (created on first run)
echo   sharing-root\          sharing storage
echo.
echo Admin token: only its salted hash is stored in the database (meta table).
echo   First start generates a random token and prints it once in this window;
echo   later starts reuse it. --admin TOKEN stores a token you choose (hash only;
echo   it replaces the previous token immediately). Reset without arguments with:
echo     build\finedu_server_c.exe admin-token --db sqlite\authority.sqlite3
echo   The FINEDU_AUTHORITY_ADMIN_TOKEN environment variable only initializes an
echo   empty database and is ignored once a hash exists.
echo.
echo Launcher options (consumed by this script):
echo   --data DIR     data directory ^(default: server-c\sqlite^)
echo   --db PATH      authority database ^(default: ^<data^>\authority.sqlite3^)
echo   --key PATH     signing key file ^(default: ^<data^>\signing-key.json^)
echo   --root PATH    sharing storage root ^(default: ^<data^>\sharing-root^)
echo   --admin TOKEN  set/rotate the admin token ^(at least 16 characters, stored as a hash^)
echo   --help         show this help
echo.
echo Other options are passed to the server, for example:
echo   --port N       listen port ^(default 8787^)
echo   --host ADDR    bind address ^(default 127.0.0.1^)
echo   --issuer NAME  token issuer ^(default finedu-authority^)
echo.
echo Examples:
echo   start-server.bat
echo   start-server.bat --port 8989
echo   start-server.bat --admin my-admin-token-0123456789
exit /b 0
