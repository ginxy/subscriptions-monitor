@echo off
cd /d "%~dp0"
if not exist "bin\SubscriptionsMonitor.exe" (
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
  if errorlevel 1 exit /b 1
)
start "" "%~dp0bin\SubscriptionsMonitor.exe" %*
