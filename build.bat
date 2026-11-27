@echo off
setlocal
cd /d "%~dp0"
call "%~dp0build-release.bat" %*
exit /b %ERRORLEVEL%
