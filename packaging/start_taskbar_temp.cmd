@echo off
rem TaskbarTemp launcher for the Scheduled Task (normal user rights; sensors come from the service).
rem It removes .NET / host environment variables that a process can set
rem (for example DOTNET_STARTUP_HOOKS) so they cannot affect the widget.
rem Keep this file ASCII-only: Windows PowerShell and cmd read it without BOM.
setlocal

for /f "delims==" %%v in ('set DOTNET_ 2^>nul') do set "%%v="
for /f "delims==" %%v in ('set COMPlus_ 2^>nul') do set "%%v="
for /f "delims==" %%v in ('set COREHOST_ 2^>nul') do set "%%v="

start "" /d "%~dp0" "%~dp0TaskbarTemp.exe"
