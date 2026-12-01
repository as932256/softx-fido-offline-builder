@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-web-host.ps1" %*
pause
