@echo off
title CarWash Monitor - Universal CCTV Vehicle Tracker
cd /d "%~dp0"
if exist "installer\app\CarWashMonitor.exe" (
    start "" "installer\app\CarWashMonitor.exe"
) else (
    echo Starting CarWash Monitor ...
    dotnet run --no-launch-profile -c Release
)
