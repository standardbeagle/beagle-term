// e2e: linux and windows: runs bctl.exe there
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { putAllAway } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * The Fleet panel's queue controls, end to end, against the FAKE tman (fixtures/fake-tman, `queueControls`): tman
 * 0.24's queue report with two waiters of project proj-a — `q-false` fits by measure (a false bottleneck) and `q-short`
 * wants more memory than is free (a real shortage) — and `start-now` / `prio` recorded in the fake's commands.log.
 * Nothing here reaches a real tman.
 *
 *   1. The Queue shows proj-a's waiters with their badges, priority and the machine's trust mode; ▲ on a run sends
 *      `tman prio <id> <n>`, the project's ▼ sends `tman prio --label repo=proj-a <n>` (after asking), and Start now
 *      explains first and then sends `tman start-now <id> --reason …`.
 *   2. A state-review false-bottleneck notice for the host shows a banner in the panel whose "Start now (1)" starts
 *      the run it means.
 */

const instance = process.env.BEAGLE_E2E_INSTANCE ?? 'e2e';
const stateDir = path.resolve(__dirname, '..', '.fake-tman', instance);
const scenario = path.join(stateDir, 'scenario.json');
const commandsLog = path.join(stateDir, 'commands.log');
const queueState = path.join(stateDir, 'queue-state.json');
const cliDir = path.resolve(__dirname, '../../../tools/bctl');

/** The daemon polls this host's tman every 5s while it aggregates (60s otherwise). */
const POLL_BUDGET = 90_000;

interface Sent { cmd: string; args: string[] }

/** What the daemon sent the fake's start-now / prio, in order. */
function sent(): Sent[] {
  try {
    return fs.readFileSync(commandsLog, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l) as Sent);
  } catch {
    return [];
  }
}

async function openFleetPanel(page: Page): Promise<void> {
  if (await page.getByTestId('fleet-panel').isVisible().catch(() => false)) return;
  await textarea(page).focus();
  await page.keyboard.press('Control+Alt+G');
  const goto = page.getByRole('dialog', { name: 'Go to terminal' });
  await expect(goto).toBeVisible({ timeout: 5_000 });
  await goto.getByRole('textbox', { name: 'Search terminals' }).fill('fleet');
  await goto.locator('.row.hit', { hasText: 'Fleet' }).click();
  await expect(page.getByTestId('fleet-panel')).toBeVisible({ timeout: 5_000 });
}

test.describe('fleet queue controls (fake tman)', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeAll(() => {
    test.skip(!fs.existsSync(stateDir),
      `no fake tman state at ${stateDir}: start the backend with -FakeTman (backend-e2e does)`);
    for (const f of [commandsLog, queueState]) fs.rmSync(f, { force: true });
    fs.writeFileSync(scenario, JSON.stringify({ queueControls: true }));
  });

  // The notice outlives its tile: left unread, it would open in place of the next spec's "All caught up".
  test.afterEach(async ({ localPage: page }) => {
    // The Fleet panel lies over the panel with the notices, and would take the press on its ×.
    const close = page.getByRole('button', { name: 'Close fleet panel' });
    if (await close.isVisible()) await close.click();
    await expect(page.getByTestId('fleet-panel')).toBeHidden();
    await putAllAway(page);
  });

  test.afterAll(async () => {
    // The tile the notice was posted from: left in its tab, the next spec's reset cannot clear it.
    await closeAllSessions();
    // Back to "no tman", so the next spec's claude is not gated.
    for (const f of [scenario, commandsLog, queueState, path.join(stateDir, 'ended.json')]) fs.rmSync(f, { force: true });
  });

  test('the queue shows each waiter by project, and prio and start-now send the tman commands', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 90_000);
    await openFleetPanel(page);
    const panel = page.getByTestId('fleet-panel');
    const project = panel.locator('[data-testid="fleet-queue-project"][data-repo="proj-a"]');
    const falseRun = project.locator('[data-testid="fleet-queue-run"][data-allocation-id="q-false"]');
    const shortRun = project.locator('[data-testid="fleet-queue-run"][data-allocation-id="q-short"]');
    await expect(falseRun).toBeVisible({ timeout: POLL_BUDGET });
    await expect(falseRun.getByTestId('fleet-queue-badge')).toHaveText('False bottleneck');
    await expect(falseRun.getByTestId('fleet-queue-predicted')).toContainText('runs ~7m');
    await expect(shortRun.getByTestId('fleet-queue-badge')).toHaveText('Short of room');
    await expect(shortRun.getByTestId('fleet-run-prio')).toHaveText('0');
    await expect(panel.locator('[data-testid="fleet-trust-mode"][data-machine="e2e-box"]')).toHaveAttribute('data-mode', 'observe');
    await panel.getByTestId('fleet-queue-view').screenshot({ path: test.info().outputPath('fleet-queue.png') });

    // ▲ on one run: tman prio <id> 1, and the row follows the next poll.
    await shortRun.getByTestId('fleet-prio-up').click();
    await expect.poll(() => sent().find((c) => c.cmd === 'prio')?.args, { timeout: 15_000 }).toEqual(['q-short', '1', '--json']);
    await expect(shortRun.getByTestId('fleet-run-prio')).toHaveText('+1', { timeout: POLL_BUDGET });

    // The project's ▼ asks first; declined, nothing is sent.
    const dialogs: string[] = [];
    let accept = false;
    const onDialog = (d: import('@playwright/test').Dialog) => { dialogs.push(d.message()); void (accept ? d.accept() : d.dismiss()); };
    page.on('dialog', onDialog);
    try {
      // One waiter is at 0 and one at +1 now: the project shows the higher, and one step down from it is 0.
      await expect(project.getByTestId('fleet-project-prio')).toHaveText('+1');
      await project.getByTestId('fleet-project-prio-down').click();
      await expect.poll(() => dialogs.length).toBe(1);
      expect(sent().filter((c) => c.cmd === 'prio')).toHaveLength(1);
      accept = true;
      await project.getByTestId('fleet-project-prio-down').click();
      await expect.poll(() => sent().filter((c) => c.cmd === 'prio').at(-1)?.args, { timeout: 15_000 })
        .toEqual(['--label', 'repo=proj-a', '0', '--json']);

      // Start now explains what it does and does not override, then sends tman start-now with the reason.
      await falseRun.getByTestId('fleet-start-now').click();
      await expect.poll(() => sent().find((c) => c.cmd === 'start-now')?.args, { timeout: 15_000 })
        .toEqual(['q-false', '--reason', 'started now from BeagleTerm by the user', '--json']);
      expect(dialogs.at(-1)).toContain('pressure guard');
      await expect(falseRun.getByTestId('fleet-queue-start-status')).toHaveText('start-now asked', { timeout: POLL_BUDGET });
    } finally {
      page.off('dialog', onDialog);
    }
  });

  test('a false-bottleneck notice shows a banner whose Start now starts the run it means', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 240_000);
    const token = randomUUID().slice(0, 8);
    const dir = fs.mkdtempSync(path.join(e2eTmpdir(), `beagle-fleet-queue-${token}-`));
    const bc = path.join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });

    // As the hub's state review posts it: a host notice keyed for this host.
    const title = `e2e-box: 1 run could start now ${token}`;
    // From a pwsh tile: only a terminal BeagleTerm started may post, and the tile carries its identity.
    const args = ['notice', 'post', '--scope', 'host', '--kind', 'update', '--category', 'state-review.alert',
      '--key', 'state-review-false-bottleneck-e2e-box', '--severity', 'warning', '--title', title];
    const script = `& ${[bc, ...args].map((a) => `'${a}'`).join(' ')}`;
    const tiles = page.locator('.children[data-active] [data-testid="process-row"]');
    const tilesBefore = await tiles.count();
    await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect.poll(() => tiles.count(), { timeout: 30_000 }).toBeGreaterThan(tilesBefore);
    // Back to the PowerShell tab: in the tile the go-to chord is the terminal's until its focus settles.
    await tiles.filter({ has: page.getByTestId('console-icon') }).first().click();
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });

    await openFleetPanel(page);
    const alert = page.getByTestId('fleet-panel').locator('[data-testid="fleet-queue-alert"][data-kind="false-bottleneck"][data-host="e2e-box"]');
    await expect(alert).toBeVisible({ timeout: 60_000 });
    await expect(alert).toContainText(title);
    const start = alert.getByTestId('fleet-queue-alert-start');
    await expect(start).toHaveText(/Start now \(1\)/, { timeout: POLL_BUDGET });
    await alert.screenshot({ path: test.info().outputPath('fleet-queue-alert.png') });

    const before = sent().filter((c) => c.cmd === 'start-now').length;
    page.once('dialog', (d) => void d.accept());
    await start.click();
    await expect.poll(() => sent().filter((c) => c.cmd === 'start-now').length, { timeout: 15_000 }).toBe(before + 1);
    expect(sent().filter((c) => c.cmd === 'start-now').at(-1)?.args[0]).toBe('q-false');
  });
});
