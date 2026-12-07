@echo off
rem Starts the engine (it lives in the notification area / tray).
rem
rem --allow-swallow is what lets a macro hide the original key from Windows. Two features need it:
rem   * leader pre-emption  (e.g. win+lshift+copilot+m+c never reaches Copilot itself)
rem   * key remapping with "hold" mode (right Alt behaves as right Ctrl while held)
rem Without it the hotkey still fires, but the original key is also passed through.
rem
rem See README.md for everything else (Chinese).
setlocal
cd /d "%~dp0"
start "" "%~dp0Kmt.Engine.exe" --allow-swallow
exit /b 0
