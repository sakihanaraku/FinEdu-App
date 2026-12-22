@echo off
rem Convenience wrapper: pass the same options as server\start-server.bat
rem   Start-Server.bat --port 8989
call "%~dp0server\start-server.bat" %*
exit /b %ERRORLEVEL%
