@echo off
chcp 65001 >nul
setlocal EnableExtensions
cd /d "%~dp0" || exit /b 1
title FinEdu GGUF 模型配置

if not exist "llm_setup.exe" (
    echo [提示] 未找到 llm_setup.exe，正在尝试编译...
    call "build_llm_setup.bat" || exit /b 1
)
if not exist "llm_setup.exe" (
    echo [错误] 未找到 llm_setup.exe，且自动编译失败。
    exit /b 1
)

"llm_setup.exe" %*
exit /b %errorlevel%
