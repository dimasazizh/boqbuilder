@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if not "%~1"=="" set "BOQ_OCR_DEVICE=%~1"
if not defined BOQ_OCR_DEVICE set "BOQ_OCR_DEVICE=auto"
call setup_env.cmd
if errorlevel 1 goto failed
set "BOQ_SOURCE=%CD%"
PowerShell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup_dotnet.ps1" -Launch
if not errorlevel 1 exit /b 0
:failed
echo BOQBuilder could not start. Check the message above and retry Launch.cmd.
pause
exit /b 1
