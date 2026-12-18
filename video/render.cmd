@echo off
setlocal
pushd "%~dp0" || exit /b 1
if not exist ".venv\Scripts\python.exe" (
    echo Run the setup commands in AGENTS.md first.
    popd
    exit /b 1
)
".venv\Scripts\python.exe" "render.py" %*
set "status=%ERRORLEVEL%"
popd
exit /b %status%
