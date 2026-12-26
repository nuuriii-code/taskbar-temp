@echo off
rem TaskbarTemp - one-click installer (asks for administrator rights via UAC).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
