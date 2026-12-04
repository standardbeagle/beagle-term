import { execFileSync, spawnSync } from 'child_process';
import { mkdtempSync } from 'fs';
import { tmpdir } from 'os';
import { join, resolve } from 'path';
import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { E2E_INSTANCE } from '../fixtures/remote-layout';
import {
  waitForSession,
  closeAllSessions,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  isWindows,
} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * `beaglectl op` — operate work through the session-server daemon with the GUI out of the picture.
 *
 * The CLI is the thing under test, so it is built from source and run as a child process against the
 * E2E instance's own daemon (`BEAGLETERM_INSTANCE=e2e`), never the installed app's. The page exists
 * only to bring that daemon up (local) or to deploy the current server build onto the host (WSL);
 * every assertion is made through the CLI's exit status and output.
 */

const instance = E2E_INSTANCE;
const cliDir = resolve(__dirname, '../../../tools/beaglectl');
let beaglectl = '';
let goMissing = false;

function run(args: string[], timeoutMs = 90_000) {
  const r = spawnSync(beaglectl, args, {
    encoding: 'utf8',
    timeout: timeoutMs,
    // UID is half of the daemon's runtime-directory name (beagle-term-<uid>-<instance>); the e2e
    // backend runs with the same value (scripts/start-backend.ps1 -IsolatedRuntime).
    env: { ...process.env, BEAGLETERM_INSTANCE: instance, UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' },
  });
  return { status: r.status, out: r.stdout ?? '', err: r.stderr ?? '' };
}

// A command that exits with a chosen status on every platform the suite runs on.
const exitWith = (code: number) => ['pwsh', '-NoProfile', '-Command', `exit ${code}`];

test.describe.configure({ mode: 'serial' });

test.describe('beaglectl op: local daemon', () => {
  test.beforeAll(async ({ localPage }) => {
    void localPage; // the fixture brings the e2e instance's local daemon up
    const dir = mkdtempSync(join(e2eTmpdir(), 'beaglectl-e2e-'));
    beaglectl = join(dir, isWindows ? 'beaglectl.exe' : 'beaglectl');
    try {
      execFileSync('go', ['build', '-o', beaglectl, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    } catch (e) {
      goMissing = true;
      throw new Error(`could not build tools/beaglectl (is Go installed?): ${(e as Error).message}`);
    }
  });

  test('wait mirrors the exit code of a command the CLI started', async () => {
    expect(goMissing).toBe(false);
    const r = run(['op', 'start', '--wait', '--timeout', '60', '--', ...exitWith(7)]);

    expect(r.status, r.err).toBe(7);
    const op = JSON.parse(r.out);
    expect(op).toMatchObject({ state: 'exited', done: true, exitCode: 7 });
  });

  test('a command keeps running after the CLI that started it has gone, and can be cancelled', async () => {
    const started = run(['op', 'start', '--', 'pwsh', '-NoProfile', '-Command', 'Start-Sleep 120']);
    expect(started.status, started.err).toBe(0);
    const { operationId } = JSON.parse(started.out);

    // Another CLI process, a moment later: the work outlived the one that started it.
    const running = JSON.parse(run(['op', 'list', '--running']).out).operations as { operationId: string }[];
    expect(running.map((o) => o.operationId)).toContain(operationId);
    expect(run(['op', 'wait', operationId, '--timeout', '1']).status).toBe(124);

    const cancelled = run(['op', 'cancel', operationId]);
    expect(cancelled.status, cancelled.err).toBe(0);
    expect(run(['op', 'wait', operationId, '--timeout', '30']).status).toBe(130);
    expect(JSON.parse(run(['op', 'get', operationId]).out).state).toBe('cancelled');
  });

  test('an agent hook can say the terminal is waiting, and the fleet list shows it until it is over', async () => {
    const started = run(['op', 'start', '--', 'pwsh', '-NoProfile', '-Command', 'Start-Sleep 120']);
    expect(started.status, started.err).toBe(0);
    const { operationId, processId } = JSON.parse(started.out);

    const report = run(['activity', 'report', '--process', processId, '--state', 'needs-input',
      '--evidence', 'Apply this edit?']);
    expect(report.status, report.err).toBe(0);

    const waiting = JSON.parse(run(['activity', 'list', '--needs-input']).out).processes as
      { processId: string; state: string; evidence?: string }[];
    expect(waiting.find((p) => p.processId === processId)).toMatchObject({
      state: 'needs-input', evidence: 'Apply this edit?' });

    // A bad state is refused, not stored.
    expect(run(['activity', 'report', '--process', processId, '--state', 'bogus']).status).not.toBe(0);

    expect(run(['op', 'cancel', operationId]).status).toBe(0);
    const after = JSON.parse(run(['activity', 'list', '--needs-input']).out).processes as { processId: string }[];
    expect(after.map((p) => p.processId)).not.toContain(processId);
  });

  test('an operation the daemon never knew is "not found", not a hang or a guess', async () => {
    const r = run(['op', 'wait', 'op-does-not-exist', '--timeout', '5']);
    expect(r.status).toBe(125);
  });

  test('--cwd starts the command where asked', async () => {
    const dir = mkdtempSync(join(e2eTmpdir(), 'beaglectl-cwd-'));
    const r = run(['op', 'start', '--wait', '--timeout', '60', '--cwd', dir, '--', 'pwsh', '-NoProfile', '-Command',
      '(Get-Location).Path']);

    expect(r.status, r.err).toBe(0);
    expect(JSON.parse(r.out).tail).toContain(dir.split(/[\\/]/).pop());
  });
});

test.describe('beaglectl op: WSL host through the --attach relay', () => {
  let distro: string | null = null;
  let ctx: BrowserContext;
  let page: Page;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !(await checkWslFixture())) return;
    distro = await getDefaultWslDistro();
    if (!distro || !(await checkWslSessionServer())) {
      distro = null;
      return;
    }
    // Connecting from the app is what deploys the CURRENT server build and starts the host's daemon.
    ctx = await browser.newContext();
    page = await ctx.newPage();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
  });

  test.afterAll(async () => {
    await ctx?.close();
    await closeAllSessions();
  });

  test('a command run on the host reports its exit code and output', async () => {
    test.skip(!distro, 'WSL with a deployed session server is not available');
    test.setTimeout(180_000);
    expect(beaglectl, 'the CLI is built by the local suite above').not.toBe('');

    const r = run(['op', 'start', '--host', `wsl://${distro}`, '--wait', '--timeout', '90', '--',
      'sh', '-c', 'echo from-the-host; exit 4']);

    expect(r.status, r.err).toBe(4);
    const op = JSON.parse(r.out);
    expect(op.tail).toContain('from-the-host');
    expect(op.sessionManagerId).toBeTruthy();
  });

  test('a host with nothing deployed fails with a message, not a hang', async () => {
    test.skip(!distro, 'WSL with a deployed session server is not available');
    const r = run(['op', 'list', '--host', 'wsl://no-such-distro-xyz'], 30_000);

    expect(r.status).not.toBe(0);
    expect(r.err.length).toBeGreaterThan(0);
  });
});
