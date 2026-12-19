@echo off
rem ZhihuFluent one-click installer. Double-click this file (do NOT "Run as administrator").
setlocal
cd /d "%~dp0"
title ZhihuFluent Setup
if not exist "%~dp0Install-ZhihuFluent.ps1" (
  echo [X] Install-ZhihuFluent.ps1 not found.
  echo     Please extract the WHOLE zip to a normal folder first, then double-click this file again.
  echo.
  pause
  exit /b 1
)
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-ZhihuFluent.ps1"
set "RC=%ERRORLEVEL%"
echo.
pause
exit /b %RC%
