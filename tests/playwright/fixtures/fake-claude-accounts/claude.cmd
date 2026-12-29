@echo off
rem The daemon knows an agent on Windows by its program's name alone, so the spec puts a node there that is called claude.exe.
set "FAKE_CLAUDE=%BEAGLE_FAKE_CLAUDE_DIR%\claude.exe"
if not exist "%FAKE_CLAUDE%" set "FAKE_CLAUDE=node"
"%FAKE_CLAUDE%" "%~dp0claude.mjs" %*
exit /b %ERRORLEVEL%
