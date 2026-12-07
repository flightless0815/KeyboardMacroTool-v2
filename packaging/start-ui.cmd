@echo off
rem Starts the configuration UI. It looks for Kmt.Engine.exe next to itself and, if no engine is
rem running for this profile, starts one on demand (with --allow-swallow).
rem
rem See README.md for everything else (Chinese).
setlocal
cd /d "%~dp0"
start "" "%~dp0Kmt.App.exe"
exit /b 0
