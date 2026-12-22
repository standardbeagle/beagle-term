@echo off
rem See _refuse.sh. The tabs between the fields are what agent-refusals-reporter.ts splits on.
set "MESSAGE=E2E: '%~1' has no stand-in here, and a browser test never starts a real agent CLI. Add one to tests/playwright/fixtures/agent-shims, or opt in by name with BEAGLE_E2E_REAL_AGENTS=%~1."
>&2 echo %MESSAGE%
if defined BEAGLE_E2E_AGENT_REFUSALS >>"%BEAGLE_E2E_AGENT_REFUSALS%" echo %DATE% %TIME%	%~1	%MESSAGE%
exit /b 127
