@echo off
setlocal
cd /d "%~dp0" || exit /b 1
set "probe=import sys, tkinter, venv; sys.exit(0 if sys.version_info[:2] == (3, 12) and sys.maxsize > 4294967296 else 1)"
set "selector="
set "base=.boq-env\Scripts\python.exe"
if exist "%base%" (
    "%base%" -I -B -c "%probe%" 2>nul
    if not errorlevel 1 goto setup
    echo The existing .boq-env is unusable. Rename it and retry Launch.cmd.
    goto failed
)
if defined BOQ_PYTHON (
    "%BOQ_PYTHON%" -I -B -c "%probe%"
    if errorlevel 1 (
        echo BOQ_PYTHON must point to 64-bit Python 3.12 with Tk and venv. Clear it for automatic setup.
        goto failed
    )
    set "base=%BOQ_PYTHON%"
    goto setup
)
py -3.12 -I -B -c "%probe%" 2>nul
if not errorlevel 1 (
    set "base=py"
    set "selector=-3.12"
    goto setup
)
for %%P in ("%LocalAppData%\Programs\Python\Python312\python.exe" "%ProgramFiles%\Python312\python.exe" "python.exe") do (
    "%%~P" -I -B -c "%probe%" 2>nul
    if not errorlevel 1 (
        set "base=%%~P"
        goto setup
    )
)
PowerShell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install_python.ps1"
if errorlevel 1 goto failed
set "base=%LocalAppData%\Programs\Python\Python312\python.exe"
"%base%" -I -B -c "%probe%"
if errorlevel 1 (
    echo Python setup finished but Python 3.12 x64 with Tk is unavailable.
    echo Modify the existing Python installation to include Tcl/Tk or set BOQ_PYTHON.
    goto failed
)
:setup
"%base%" %selector% -I -B launch_setup.py %1
exit /b %errorlevel%
:failed
exit /b 1
