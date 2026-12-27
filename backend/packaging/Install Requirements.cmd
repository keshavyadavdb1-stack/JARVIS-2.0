@echo off
rem Double-click this once before the first start of JARVIS.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0app\install-requirements.ps1" %*
echo.
pause
