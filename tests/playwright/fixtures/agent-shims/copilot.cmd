@echo off
rem E2E stand-in for the GitHub Copilot CLI as an ACP agent: `copilot --acp --stdio` answers as the
rem mock ACP agent (tests/BeagleTerm.Tests/Fixtures/mock-acp.js); the flags are ignored. See ./copilot.
node "%~dp0..\..\..\BeagleTerm.Tests\Fixtures\mock-acp.js"
exit /b %ERRORLEVEL%
