@echo off
setlocal
cd /d "%~dp0"

rem Decision Studio 自己完結型 (self-contained) .exe ビルドスクリプト
rem 例: publish.cmd / publish.cmd -Zip / publish.cmd -Runtime win-arm64
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Publish-Desktop.ps1" %*
set "EXIT_CODE=%ERRORLEVEL%"

if not "%EXIT_CODE%"=="0" (
    echo.
    echo [ERROR] Publish failed with exit code %EXIT_CODE%.
    pause
    exit /b %EXIT_CODE%
)

echo %cmdcmdline% | find /i "%~0" >nul
if not errorlevel 1 pause
exit /b 0
