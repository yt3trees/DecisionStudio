@echo off
setlocal
cd /d "%~dp0"

rem Decision Studio デスクトップアプリ (開発用起動)
dotnet run --project .\src\Decision.Desktop -- %*
if errorlevel 1 pause
