import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { textarea } from '../fixtures';

/**
 * Fleet allocation, end to end, against a FAKE tman (fixtures/fake-tman), so this runs on any
 * win-e2e box whatever tman it has installed.
 *
 * The E2E backend (scripts/start-backend-e2e.ps1 → start-backend.ps1 -FakeTman) points the daemon at
 * the fake with BEAGLE_TMAN and at a one-machine inventory (`e2e-box`) with FLEET_MACHINES_FILE.
 * The fake answers "no tman" until this spec writes its scenario, so no other spec's claude is gated.
 * The scenario is a full `agents` queue: one slot, held, one booking already waiting. So:
 *  - the Fleet panel (from the go-to overlay and from the dock's Fleet row) shows the host card with
 *    a slots bar and the allocation rows, and Cancel on a run asks first;
 *  - `/x claude` waits for an agent slot, 2nd in line, and Cancel ends the wait without starting it.
 */

const ACTIVE = '.desktop-content:not(.hidden)';
const instance = process.env.BEAGLE_E2E_INSTANCE ?? 'e2e';
const stateDir = path.resolve(__dirname, '..', '.fake-tman', instance);
const scenario = path.join(stateDir, 'scenario.json');

/** The daemon polls this host's tman every 5s while it aggregates (60s otherwise). */
const POLL_BUDGET = 90_000;

async function openDockRail(page: Page): Promise<void> {
  const rail = page.locator('aside.dock-sidebar');
  if (!(await rail.isVisible().catch(() => false))) {
    await page.locator('.status-btn.dock-toggle').click();
    await expect(rail).toBeVisible({ timeout: 5_000 });
  }
}

async function openFleetFromGoto(page: Page): Promise<void> {
  await textarea(page).focus();
  await page.keyboard.press('Control+Alt+G');
  const goto = page.getByRole('dialog', { name: 'Go to terminal' });
  await expect(goto).toBeVisible({ timeout: 5_000 });
  await goto.getByRole('textbox', { name: 'Search terminals' }).fill('fleet');
  await goto.locator('.row.hit', { hasText: 'Fleet' }).click();
  await expect(page.getByTestId('fleet-panel')).toBeVisible({ timeout: 5_000 });
}

async function closePanel(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Close fleet panel' }).click();
  await expect(page.getByTestId('fleet-panel')).toHaveCount(0);
}

test.describe('fleet allocation (fake tman)', () => {
  test.describe.configure({ mode: 'serial' });

  test.beforeAll(() => {
    test.skip(!fs.existsSync(stateDir),
      `no fake tman state at ${stateDir}: start the backend with -FakeTman (backend-e2e does)`);
    fs.writeFileSync(scenario, JSON.stringify({ agentsFull: true }));
  });

  test.afterAll(() => {
    // Back to "no tman", so the next spec's claude is not gated; live holds are the daemon's to end.
    fs.rmSync(scenario, { force: true });
    fs.rmSync(path.join(stateDir, 'ended.json'), { force: true });
  });

  test('the Fleet panel opens from the go-to overlay and the dock, and shows the host and its bookings', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 60_000);

    // The dock's Fleet section appears once the daemon answers fleet.allocation: one line per host,
    // whose agents column says the queue is full once the daemon has polled the fake, and whose
    // sparklines draw what the fake reports in use (booked 2 + 0.5 unattributed of 8 cores).
    await openDockRail(page);
    const line = page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"]');
    await expect(line.getByTestId('dock-fleet-agents')).toHaveText('1/1', { timeout: POLL_BUDGET });
    await expect(line).toHaveAttribute('data-state', 'ok');
    await expect(line.getByTestId('fleet-sparkline').first()).toHaveAttribute('aria-label', /^CPU \d+% now; last 30 min$/, { timeout: POLL_BUDGET });
    await page.getByTestId('dock-fleet-lines').screenshot({ path: test.info().outputPath('dock-fleet-lines.png') });

    // From the go-to overlay ("palette").
    await openFleetFromGoto(page);
    const panel = page.getByTestId('fleet-panel');

    const card = panel.locator('[data-testid="fleet-host"][data-host="e2e-box"]');
    await expect(card).toBeVisible();
    await expect(card.locator('[data-testid="fleet-bar"][data-resource="slots"]')).toContainText('1 / 1');
    await expect(card.locator('[data-testid="fleet-bar"][data-resource="cores"]')).toBeVisible();
    const build = panel.locator('[data-testid="fleet-allocation-row"][data-allocation-id="r-build"]');
    await expect(build).toBeVisible();
    await expect(build).toContainText('node');
    await expect(build).not.toContainText('NEVER-SHOWN');
    await expect(panel.locator('[data-testid="fleet-allocation-row"][data-allocation-id="h-ahead"]')).toHaveAttribute('data-state', 'waiting');

    // Cancel asks first; dismissed, nothing is cancelled.
    let question = '';
    page.once('dialog', (d) => { question = d.message(); void d.dismiss(); });
    await build.getByTestId('fleet-cancel').click();
    await expect.poll(() => question, { timeout: 5_000 }).toMatch(/^Cancel "node[^"]*".* on e2e-box\? This ends what it is running\./);
    await expect(build).toBeVisible();
    await expect(panel.getByTestId('fleet-notice')).toHaveCount(0);
    await closePanel(page);

    // From the dock's Fleet row.
    await openDockRail(page);
    await page.getByTestId('dock-fleet-open').click();
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(card).toBeVisible();
    await closePanel(page);

    // From the host's own line, by keyboard: the panel opens at that host, its card focused.
    await openDockRail(page);
    await line.focus();
    await page.keyboard.press('Enter');
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(card).toHaveAttribute('data-focused', 'true');
    await expect(card).toBeFocused();
    await closePanel(page);
  });

  test('an agent waits for its slot, and Cancel ends the wait without starting it', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 60_000);
    // The gate reads the last poll: wait until the daemon has seen the full queue.
    await openDockRail(page);
    await expect(page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"] [data-testid="dock-fleet-agents"]'))
      .toHaveText('1/1', { timeout: POLL_BUDGET });

    const before = await page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`).count();
    await textarea(page).fill('/x claude');
    await textarea(page).press('Enter');

    const wait = page.locator(`${ACTIVE} .exec-slot:not(.parked) [data-testid="pty-slot-wait"]`).last();
    await expect(page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`)).toHaveCount(before + 1, { timeout: 30_000 });
    // Its place comes from the queue report (the hold's bthold label), at the next poll.
    await expect(wait.getByTestId('pty-slot-wait-text'))
      .toHaveText('Waiting for an agent slot · 2nd in line on e2e-box', { timeout: POLL_BUDGET });
    await expect(wait).toHaveAttribute('data-state', /working|stalled/);
    const allocationId = await wait.getAttribute('data-allocation-id');
    expect(allocationId).toBeTruthy();

    // The Fleet panel shows the same wait as this window's agent slot.
    await openFleetFromGoto(page);
    const row = page.locator(`[data-testid="fleet-allocation-row"][data-allocation-id="${allocationId}"]`);
    await expect(row).toHaveAttribute('data-state', 'waiting', { timeout: 10_000 });
    await closePanel(page);

    const executionId = await page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`).filter({ has: page.locator('[data-testid="pty-slot-wait"]') }).last()
      .getAttribute('data-execution-id');
    expect(executionId).toBeTruthy();
    const block = page.locator(`${ACTIVE} .execution-block[data-execution-id="${executionId}"]`);
    await wait.getByTestId('pty-slot-cancel').click();
    await expect(page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`)).toHaveCount(before, { timeout: 15_000 });
    // The daemon answered the spawn slot-cancelled: the block says so, and nothing started.
    await expect(block).toContainText('Cancelled while waiting for an agent slot; claude did not start', { timeout: 10_000 });
    // The hold is gone from the daemon's own record too.
    await openFleetFromGoto(page);
    await expect(page.locator(`[data-testid="fleet-allocation-row"][data-allocation-id="${allocationId}"]`)).toHaveCount(0, { timeout: POLL_BUDGET });
    await closePanel(page);
  });
});
