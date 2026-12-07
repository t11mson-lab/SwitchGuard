@echo off
setlocal
cd /d "%~dp0"
if not exist "%~dp0SwitchGuard.exe" (
  echo SwitchGuard.exe is missing. Extract the entire portable ZIP first.
  pause
  exit /b 1
)
if not defined SWITCHGUARD_PORT set "SWITCHGUARD_PORT=5088"
echo SwitchGuard - http://127.0.0.1:%SWITCHGUARD_PORT%
echo Open this address in your browser. Keep this window open.
echo Stop: Ctrl+C. No installation or administrator rights required.
echo.
"%~dp0SwitchGuard.exe"
set "switchguard_result=%errorlevel%"
if not "%switchguard_result%"=="0" (
  echo.
  echo SwitchGuard exited with code %switchguard_result%.
  echo Please copy the error above.
  pause
)
exit /b %switchguard_result%
