import { readFileSync, rmSync, writeFileSync, mkdtempSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import {
  closeAllSessions,
  waitForSession,
  runCommand,
  textarea,
  executionOutput,
  e2eSessionDaemons,
} from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * An idle desktop shell outlives a GUI that is gone for longer than the abandonment sweep (B02).
 *
 * The daemon disposed any session manager detached for ten minutes that had no running work, so a
 * pane's runspace — variables, functions, environment, directory — was gone after lunch while the
 * pane came back looking like the same session. A manager connected with a sessionKey (a pane's
 * persisted process id) is now kept until it is shut down.
 *
 * "Detached" is the daemon's view: its client is the GUI BACKEND, not the page, so closing a page
 * detaches nothing. The scenario needs the backend gone across the real threshold — ten minutes
 * detached plus up to one two-minute sweep (SessionServer.AbandonedSessionTtl, StartAbandonedSweep;
 * there is no knob that shortens it) — and nothing inside one Playwright process can stop and
 * restart the backend (tman reaps a run it finds mid-way). So it is two phases, opt-in, and run
 * ALONE, like the chaos scenarios in connect-restore-robustness.spec.ts:
 *
 * The two phases hand over through a file the operator names (BEAGLE_E2E_SHELL_RETENTION_STATE, any path in a
 * directory of your own); it used to be a fixed name in the OS temp directory, which any other run could read or write.
 *
 *   $env:BEAGLE_E2E_SHELL_RETENTION_STATE = "$HOME\bt-retention.json"
 *   BEAGLE_E2E_SHELL_RETENTION=setup  tman e2e1 tests/detached-shell-retention.spec.ts
 *   Stop-Process -Id (Get-Process BeagleTerm).Id -Force   # the GUI process ONLY
 *   # wait at least 13 minutes, making NO tman call meanwhile
 *   Start-Process tman -ArgumentList 'run','--name','backend','--replace','--alias','backend-e2e','-NoBuild' -WindowStyle Hidden
 *   BEAGLE_E2E_SHELL_RETENTION=verify tman e2e1 tests/detached-shell-retention.spec.ts
 *
 * How the GUI goes away matters. The daemon is the backend's child, so `tman kill backend` ends
 * the whole tree, daemon included — that is a daemon restart, not a GUI exit. Stopping only
 * BeagleTerm.exe is what a user's quit looks like: the daemon lives on and sees its client drop.
 * Its runner then counts as finished, so a tman call during the wait may sweep the orphaned
 * daemon. A daemon started by hand rather than by the backend is not a stand-in either: under
 * tman its `sm.connect` never answered (not pursued — the backend never launches it that way).
 *
 * Verify refuses to pass vacuously: the same daemon must still be running (a daemon restart loses
 * every runspace by design and proves nothing here), and the setup must be old enough.
 */

const PHASE = process.env.BEAGLE_E2E_SHELL_RETENTION ?? '';
const STATE_FILE = process.env.BEAGLE_E2E_SHELL_RETENTION_STATE ?? '';
/** Ten minutes detached plus a full two-minute sweep interval, with margin. */
const MIN_ABSENCE_MS = 12.5 * 60_000;

interface RetentionState {
  marker: string;
  dir: string;
  setupAt: number;
  daemonPids: number[];
}

test.describe('a detached idle shell across the abandonment sweep', () => {
  test.skip(PHASE !== 'setup' && PHASE !== 'verify',
    'opt-in, two phases around a backend outage: set BEAGLE_E2E_SHELL_RETENTION=setup|verify (see the file header)');
  test.skip(!STATE_FILE, 'set BEAGLE_E2E_SHELL_RETENTION_STATE to the file the two phases hand over through');

  test('setup: a shell with state, left by its GUI', async ({ browser }) => {
    test.skip(PHASE !== 'setup', 'setup phase only');
    await closeAllSessions();
    const marker = `kept-${Math.random().toString(36).slice(2, 10)}`;
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-retention-'));
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await installBackendSocketSeam(page);
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `$global:beagleRetentionMarker = '${marker}'`);
      await runCommand(page, `function global:Get-BeagleRetention { 'fn-${marker}' }`);
      await runCommand(page, `$env:BEAGLE_RETENTION_ENV = 'env-${marker}'`);
      await runCommand(page, `Set-Location -LiteralPath '${dir}'`);
      await runCommand(page, `Write-Output ('now=' + $global:beagleRetentionMarker)`);
      await expect(executionOutput(page).last()).toContainText(`now=${marker}`);
      // The desktop and its process must be on record for the restore to find them.
      await waitForLayoutPersisted(page, (ds) => ds.some((d) => d.processes.length > 0));
    } finally {
      await context.close();
    }
    const daemonPids = e2eSessionDaemons().map((d) => d.pid);
    expect(daemonPids.length, 'no E2E local daemon is recorded').toBeGreaterThan(0);
    const state: RetentionState = { marker, dir, setupAt: Date.now(), daemonPids };
    writeFileSync(STATE_FILE, JSON.stringify(state));
    console.log(`[retention] setup at ${new Date(state.setupAt).toISOString()}; stop the backend now and wait >= ${MIN_ABSENCE_MS / 60_000} min`);
  });

  test('verify: the restored pane is the same shell, state intact', async ({ browser }) => {
    test.skip(PHASE !== 'verify', 'verify phase only');
    test.setTimeout(180_000);
    const state = JSON.parse(readFileSync(STATE_FILE, 'utf8')) as RetentionState;
    const absentMs = Date.now() - state.setupAt;
    expect(absentMs, `only ${(absentMs / 60_000).toFixed(1)} min since setup: the sweep threshold was not crossed`)
      .toBeGreaterThanOrEqual(MIN_ABSENCE_MS);
    const pidsNow = e2eSessionDaemons().map((d) => d.pid);
    expect(pidsNow.some((p) => state.daemonPids.includes(p)),
      `the local daemon was restarted (was ${state.daemonPids}, now ${pidsNow}) — that loses runspaces by design and proves nothing`)
      .toBe(true);

    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await installBackendSocketSeam(page);
      // The restore path, not ?auto-session: the pane reconnects under its persisted process id.
      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await waitForRestoreSettled(page);

      await runCommand(page,
        `Write-Output ('var=' + $global:beagleRetentionMarker + ' fn=' + (Get-BeagleRetention) + ' env=' + $env:BEAGLE_RETENTION_ENV + ' cwd=' + (Get-Location).Path)`);
      const text = await executionOutput(page).last().innerText();
      expect(text, 'the shell\'s variables were lost while the GUI was away').toContain(`var=${state.marker}`);
      expect(text, 'the shell\'s functions were lost').toContain(`fn=fn-${state.marker}`);
      expect(text, 'the shell\'s environment was lost').toContain(`env=env-${state.marker}`);
      expect(text, 'the shell\'s directory was lost').toContain(`cwd=${state.dir}`);
    } finally {
      await context.close();
      await closeAllSessions();
      rmSync(state.dir, { recursive: true, force: true });
      rmSync(STATE_FILE, { force: true });
    }
  });
});
