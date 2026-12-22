@echo off
if "%_FINEDU_OFFLINE_UTF8_BOOTSTRAP%"=="1" goto run_utf8
set "_FINEDU_OFFLINE_UTF8_BOOTSTRAP=1"
chcp 65001 >nul
cmd.exe /d /c ""%~f0" %*"
set "_FINEDU_OFFLINE_RC=%ERRORLEVEL%"
set "_FINEDU_OFFLINE_UTF8_BOOTSTRAP="
exit /b %_FINEDU_OFFLINE_RC%

:run_utf8
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1
title FinEdu 离线模式

rem Offline-only judge/demo entry point. The backend will not probe or use the
rem remote authority; login is forced to the local offline grant and all
rem inference stays in the local C/llama.cpp worker.
set "FINEDU_OFFLINE_ONLY=1"
set "FINEDU_LOCAL_C_AUTH=1"
set "FINEDU_NO_PAUSE=1"

set "SKIP_SETUP="

:parse_args
if "%~1"=="" goto args_done
if /I "%~1"=="--no-install" set "SKIP_SETUP=1"
if /I "%~1"=="--skip-setup" set "SKIP_SETUP=1"
if /I "%~1"=="--help" goto show_help
if /I "%~1"=="-h" goto show_help
shift
goto parse_args

:show_help
echo 用法: start_offline.cmd [--no-install]
echo   --no-install    不检查或安装本地模型，直接启动应用
echo   --skip-setup    同 --no-install
popd
exit /b 0

:args_done
set "MODEL_TARGET=server-c\build\local\model.gguf"
if defined SKIP_SETUP goto skip_model_setup
if exist "%MODEL_TARGET%" goto launch_app
goto model_setup_menu

:model_setup_menu
echo.
echo [提示] 未检测到本地 GGUF 模型: "%MODEL_TARGET%"
echo         本地问答需要 GGUF 模型才能使用；可以先配置，或暂不安装直接启动。
echo.
echo   [1] 安装 Qwen3-1.7B Q4_K_M（约 1.2 GiB，推荐）
echo   [2] 配置已有 GGUF 模型文件
echo   [3] 不安装，直接启动（本地问答不可用）
echo   [4] 退出
set "SETUP_CHOICE="
set /p "SETUP_CHOICE=请选择 [1-4]: "
if not defined SETUP_CHOICE goto model_setup_menu
if "%SETUP_CHOICE%"=="1" goto install_qwen
if "%SETUP_CHOICE%"=="2" goto choose_existing_model
if "%SETUP_CHOICE%"=="3" goto skip_model_setup
if "%SETUP_CHOICE%"=="4" goto exit_offline
goto model_setup_menu

:install_qwen
call :ensure_setup
if errorlevel 1 goto model_setup_menu
"%~dp0llm_setup.exe" --qwen
if errorlevel 1 goto setup_incomplete
goto launch_app

:choose_existing_model
set "MODEL_PATH="
set /p "MODEL_PATH=请输入或拖入 GGUF 文件完整路径: "
if not defined MODEL_PATH goto model_setup_menu
set "MODEL_PATH=%MODEL_PATH:"=%"
if not defined MODEL_PATH goto model_setup_menu
call :ensure_setup
if errorlevel 1 goto model_setup_menu
"%~dp0llm_setup.exe" --model "%MODEL_PATH%"
if errorlevel 1 goto setup_incomplete
goto launch_app

:setup_incomplete
echo.
echo [错误] 模型配置未完成。可以重试，或选择 [3] 不安装直接启动。
echo.
goto model_setup_menu

:skip_model_setup
if defined SKIP_SETUP echo [信息] 已跳过模型安装，继续启动 FinEdu。
if not defined SKIP_SETUP echo [信息] 已选择不安装模型，继续启动 FinEdu。
goto launch_app

:ensure_setup
if exist "%~dp0llm_setup.exe" exit /b 0
echo [提示] 未找到 llm_setup.exe，正在尝试编译...
call "%~dp0build_llm_setup.bat"
if errorlevel 1 exit /b 1
if not exist "%~dp0llm_setup.exe" exit /b 1
exit /b 0

:launch_app
call "%~dp0Start.cmd"
set "RC=%ERRORLEVEL%"
popd
exit /b %RC%

:exit_offline
popd
exit /b 0
