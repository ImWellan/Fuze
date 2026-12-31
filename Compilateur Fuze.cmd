@echo off
setlocal
title Compilateur Fuze
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -STA -ExecutionPolicy RemoteSigned -File "%~dp0tools\BuildFuzeWindowsSetup.ps1" -Interactive
set "FUZE_BUILD_RESULT=%ERRORLEVEL%"
echo.
pause
exit /b %FUZE_BUILD_RESULT%
