@echo off
setlocal
cd /d "%~dp0"

if "%DECISION_URL%"=="" set "DECISION_URL=http://localhost:5000"

echo ==================================================
echo   Decision Studio Web GUI
echo   URL: %DECISION_URL%
echo ==================================================
echo.

dotnet run --project .\src\Decision.Web -- --urls "%DECISION_URL%" %*
if errorlevel 1 pause