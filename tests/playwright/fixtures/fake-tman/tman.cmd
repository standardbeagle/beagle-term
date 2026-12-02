@echo off
node "%~dp0fake-tman.mjs" %*
exit /b %ERRORLEVEL%
