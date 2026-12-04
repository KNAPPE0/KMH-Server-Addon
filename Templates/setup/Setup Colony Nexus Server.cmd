@echo off
rem Starts the Colony Nexus setup wizard for the server in this folder.
cd /d "%~dp0"
KMHServerAddon.exe setup %*
echo.
pause
