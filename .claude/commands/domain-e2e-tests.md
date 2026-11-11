# E2E Testing Domain Guide

You are working on BeagleTerm's end-to-end tests (Playwright). Before making changes, review this checklist.

## Setup Requirements

### Prerequisites
1. Session server artifacts are built automatically by `global-setup.ts` before Playwright tests run.
   To opt out for a specialized local run, set `BEAGLE_SKIP_SESSION_SERVER_BUILD=true`.
   Manual fallback:
   ```bash
   dotnet build src/BeagleTerm.SessionServer -o src/BeagleTerm/bin/Debug/net10.0/
   ```
   Without this, all `createSession` calls fail with "Local bridge is not available".

2. Start backend:
   ```bash
   PSHOME=$(dirname $(which pwsh)) nohup dotnet run \
     --project src/BeagleTerm/BeagleTerm.csproj \
     -p:SkipFrontend=true -- --dev-server --port 5280 > /tmp/backend.log 2>&1 &
   ```

3. Start frontend:
   ```bash
   cd src/BeagleTerm.Frontend && pnpm dev &
   ```

4. Run tests:
   ```bash
   cd tests/playwright && pnpm test
   cd tests/playwright && npx playwright test tests/desktops.spec.ts  # single file
   cd tests/playwright && pnpm test:headed  # with browser visible
   ```

## Pre-Change Checklist

- [ ] Both servers running before tests
- [ ] Session server DLL built and in output directory
- [ ] Backend restarted if >70 tests already ran (runspace exhaustion)
- [ ] Mock Claude configured: `BEAGLE_CLAUDE_PATH="node tests/playwright/fixtures/mock-claude.js"`
- [ ] Port configuration in sync: backend (5280), Vite proxy, Playwright baseURL
- [ ] Tests run from WSL (required for Playwright)

## Test Structure

```typescript
import { test, expect } from '@playwright/test';

test.describe('Feature', () => {
  test('should do thing', async ({ page }) => {
    await page.goto('/');
    // Wait for app initialization
    await page.waitForSelector('.command-input');
    // ...
  });
});
```

## Selector Gotchas

- `.sidebar` is the desktop switcher (`nav.sidebar`); the right rail is `aside.dock-sidebar` (docked processes, background commands, jobs — it absorbed the old `aside.sidebar` background panel)
  - Use `aside.dock-sidebar` for the dock; it is always in the DOM, hidden by CSS when empty or put away
- `.execution-block` is correct (not `.execution`)
- `.tab-new` button is in DesktopSidebar, not TabBar
- Svelte preserves class names but hashes component styles

## Critical Test Patterns

### Multi-Desktop Isolation (REQUIRED for session features)
```typescript
// Create second desktop and verify isolation
await addDesktop(page, 'local');
await runCommand(page, 'Write-Output "desktop-2-marker"');
await switchTo(page, 0);
await assertNotHasMarker(page, 'desktop-2-marker');
```

### Correlation ID Testing
```typescript
// Verify concurrent session creation doesn't cross-contaminate
const correlationId = crypto.randomUUID();
// ... send with correlationId, verify created event matches
```

## Testing Requirements

- All session features MUST have multi-desktop tests
- Test output isolation between desktops
- Test state preservation on desktop switch (scroll, history, terminal content)
- Test reconnection scenarios for workspace connections
- Use `global-setup.ts` fixtures for SSH Docker and Docker PTY tests
- Use `readXtermContent(page)` for PTY output assertions; xterm renders to canvas, so DOM text assertions are insufficient.
- Use `readXtermGeometry(page)` for viewport/resize assertions.
- Prefer cold-start UI journey tests (`page.goto('/')` + connection picker) for connection flows; use `/?auto-session` only when the picker is not under test.

## Completion Discipline

- Default: E2E infrastructure tasks should not be marked complete until relevant Docker/WSL/SSH Playwright specs pass.
- Exception: documentation-only changes and explicitly user-overridden work may be completed with a comment explaining why full Docker validation was skipped or deferred.
- If validation fails for an unrelated fixture or environment problem, create/link a blocker task and include the failing command plus result in the task comment.

## Known Issues

- Basic health endpoint returns 200 even when sessions can't be created; use `/health/session-capacity` in dev server runs for bridge/session diagnostics.
- `global-setup.ts` auto-starts SSH Docker and Docker PTY fixtures — failures are non-blocking
- Backend port 5280 can get stale Windows HttpListener ACL — use different port if EACCES

## Common Pitfalls

- Not restarting backend between large test runs — runspace exhaustion causes silent failures
- Forgetting to build SessionServer.dll — all session creates fail
- Wrong selector for sidebar elements (div vs aside)
- Not waiting for app initialization before interacting
- Running tests from Windows instead of WSL
