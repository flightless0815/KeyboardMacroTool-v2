@echo off
rem Demo playground: engine + config UI on the copy under examples\demo-config.
rem
rem Why a copy: it never touches the real configuration (%ProgramData%\KeyboardMacroTool), and it runs
rem under its own profile ("demo"), so it can run side by side with a normal engine instance.
rem
rem See README.md for the macros it contains (Chinese).
setlocal
cd /d "%~dp0"
start "" "%~dp0Kmt.Engine.exe" --allow-swallow --profile demo --config-dir "%~dp0examples\demo-config"
timeout /t 2 /nobreak >nul
start "" "%~dp0Kmt.App.exe" --profile demo --config-dir "%~dp0examples\demo-config"
exit /b 0
