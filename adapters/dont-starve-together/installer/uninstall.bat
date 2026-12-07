@echo off
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
set "sidekick_exit=%errorlevel%"
if "%~1"=="" pause
exit /b %sidekick_exit%
