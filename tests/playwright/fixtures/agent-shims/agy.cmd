@echo off
rem E2E stand-in for the Antigravity CLI (agy): speaks ACP (the mock agent) only as `agy acp [flags]`;
rem any other first argument is its interactive mode, which on a pipe answers nothing. See ./agy.
if /i "%~1"=="acp" (
  set MOCK_ACP_MODES=agy
  node "%~dp0..\..\..\BeagleTerm.Tests\Fixtures\mock-acp.js"
  exit /b %ERRORLEVEL%
)
more >nul
exit /b 0
