# E2E Testing Barriers

This project now has Playwright coverage for local sessions, PTY/xterm, WSL/SSH remoting, desktops, slash commands, and background UI, but full "terminal recording" style journeys need a few specific supports.

## Current barriers and mitigations

1. **Session server artifacts**: Playwright `global-setup.ts` now builds the local SessionServer and publishes linux-x64 SC/FD deployment outputs before tests run. Use `BEAGLE_SKIP_SESSION_SERVER_BUILD=true` only for intentional specialized runs.
2. **xterm canvas output**: xterm output is not DOM text. Use `readXtermContent(page)` to read the exposed xterm buffer in dev/test mode and `readXtermGeometry(page)` for resize assertions.
3. **Cold-start connection journeys**: `connection-ui-flow.spec.ts` includes local picker flows and multi-desktop local isolation. Add WSL/SSH variants beside that file rather than relying only on `/?auto-session`.
4. **Docker fixtures**: `global-setup.ts` runs fixture setup through WSL on Windows and regular bash elsewhere. Fixture failures remain non-blocking so unavailable Docker does not mask unrelated test results.
5. **WSL/SSH deployment versions**: WSL may write `.version-fd` when framework-dependent deployment is selected or `.version` for self-contained deployment; tests should accept the selected deployment mode.
6. **Runspace exhaustion**: The dev backend exposes `/health/session-capacity` for a stronger diagnostic than the basic health response.
7. **Background jobs**: PowerShell `Start-Job` support exists through Beagle job functions, but full session-server event forwarding remains the important coverage area for background task UI tests.

## Completion guidance

E2E infrastructure work should normally include the relevant Docker/WSL/SSH Playwright validation before being marked complete. If a user explicitly overrides that rule or validation is blocked by an unrelated fixture/environment failure, record the command, result, and blocker task in Dart.
