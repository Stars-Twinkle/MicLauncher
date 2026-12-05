@echo off
rem MicLauncher build helper for machines where PowerShell script execution is restricted.
rem Usage:  tools\build.cmd [Debug^|Release] [-Run] [-Publish] [-Rebuild]
setlocal
set "SCRIPT=%~dp0build.ps1"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
exit /b %ERRORLEVEL%
