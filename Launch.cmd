@echo off
setlocal
cd /d "%~dp0" || exit /b 1
python -I -B launch_setup.py
if errorlevel 1 goto failed
python -B takeoff.py
if not errorlevel 1 exit /b 0
:failed
echo BOQBuilder could not start. Check the message above and retry Launch.cmd.
pause
exit /b 1
