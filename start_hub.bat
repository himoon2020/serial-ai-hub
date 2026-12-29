@echo off
cd /d "%~dp0"
if not exist "config.json" if exist "config.example.json" (
    copy /y "config.example.json" "config.json" >nul
)
if not exist "bin\serial-ai-hub.exe" (
    powershell -ExecutionPolicy Bypass -File "%~dp0build.ps1"
)
"bin\serial-ai-hub.exe" serve --config "%~dp0config.json" --open
pause
