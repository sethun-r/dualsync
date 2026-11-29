@echo off
title DualSync installer
cd /d "%~dp0"
if not exist "%~dp0scripts\install.ps1" (
  echo.
  echo  Please extract the whole ZIP file first ^(right-click the ZIP, "Extract All..."^),
  echo  then double-click Install-DualSync.bat inside the extracted folder.
  echo.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install.ps1"
echo.
pause
