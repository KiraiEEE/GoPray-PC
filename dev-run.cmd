@echo off
rem Test launcher behind the "GoPray (dev)" desktop shortcut. Always the Debug build, always
rem rebuilt from the current source, and always a fresh instance: GoPray is single-instance, so
rem launching while an older copy runs would only wake that older copy.
title GoPray (dev)
cd /d "%~dp0"

taskkill /im GoPray.exe /f >nul 2>&1

echo Building GoPray (Debug)...
dotnet build GoPray.csproj -c Debug -nologo -v q
if errorlevel 1 (
    echo.
    echo Build failed - see the errors above.
    pause
    exit /b 1
)

start "" "%~dp0bin\Debug\net8.0-windows\GoPray.exe"
