@echo off
chcp 65001 >nul
setlocal EnableExtensions
cd /d "%~dp0" || exit /b 1

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VSDIR="
if exist "%VSWHERE%" (
    for /f "usebackq delims=" %%I in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDIR=%%I"
)

if not defined VSDIR (
    for %%E in (BuildTools Community Professional Enterprise) do (
        if not defined VSDIR if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\2017\%%E\VC\Auxiliary\Build\vcvars64.bat" set "VSDIR=%ProgramFiles(x86)%\Microsoft Visual Studio\2017\%%E"
        if not defined VSDIR if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\2019\%%E\VC\Auxiliary\Build\vcvars64.bat" set "VSDIR=%ProgramFiles(x86)%\Microsoft Visual Studio\2019\%%E"
        if not defined VSDIR if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\%%E\VC\Auxiliary\Build\vcvars64.bat" set "VSDIR=%ProgramFiles(x86)%\Microsoft Visual Studio\2022\%%E"
    )
)

if not defined VSDIR (
    echo [错误] 未找到带有 x64 C 编译器的 Visual Studio 2017 或更高版本。
    echo        请安装“使用 C++ 的桌面开发”工作负载后重试。
    exit /b 1
)

set "VCVARS=%VSDIR%\VC\Auxiliary\Build\vcvars64.bat"
if not exist "%VCVARS%" (
    echo [错误] 未找到 vcvars64.bat: "%VCVARS%"
    exit /b 1
)

call "%VCVARS%" >nul
if errorlevel 1 (
    echo [错误] 初始化 MSVC 编译环境失败。
    exit /b 1
)

cl /nologo /O2 /W4 /utf-8 /DUNICODE /D_UNICODE llm_setup.c /Fe:llm_setup.exe bcrypt.lib winhttp.lib
set "RC=%ERRORLEVEL%"
if exist llm_setup.obj del /q llm_setup.obj
if not "%RC%"=="0" (
    echo [错误] 编译失败。
    exit /b %RC%
)

echo [成功] 已生成 llm_setup.exe
exit /b 0
