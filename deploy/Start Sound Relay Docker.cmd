@echo off
powershell.exe -NoProfile -File "%~dp0Start-LaptopRelay.ps1"
if errorlevel 1 pause
