@echo off
cd /d "%~dp0"
powershell.exe -NoProfile -File "%~dp0tools\build-android.ps1"
if errorlevel 1 (
  echo Android build failed. See the error above.
  pause
  exit /b 1
)
echo Android build and package checks completed.
pause
