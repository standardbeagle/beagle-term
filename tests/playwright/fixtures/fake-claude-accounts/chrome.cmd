@echo off
rem cmd ends the command at the first "&" of an address, so chrome.mjs takes the address from the whole line.
setlocal EnableDelayedExpansion
set "FAKE_CHROME_LINE=!CMDCMDLINE!"
node "%~dp0chrome.mjs" %*
exit /b %ERRORLEVEL%
