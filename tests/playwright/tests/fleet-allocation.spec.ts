// e2e: windows: local shell or ConPTY terminal
import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { textarea, addDesktop, tabs, selectSessionsLens, resetAppState } from '../fixtures';

/**
 * Fleet allocation, end to end, against a FAKE tman (fixtures/fake-tman), so this runs on any
 * win-e2e box whatever tman it has installed.
 *
 * The E2E backend (scripts/start-backend-e2e.ps1 → start-backend.ps1 -FakeTman) points the daemon at
 * the fake with BEAGLE_TMAN and at a one-machine inventory (`e2e-box`) with FLEET_MACHINES_FILE.
 * The fake answers "no tman" until this spec writes its scenario, so no other spec's claude is gated.
 * The scenario is a full `agents` queue: one slot, held, one booking already waiting. So:
 *  - the Fleet panel (from the go-to overlay and from the rail's Fleet lens) shows the host card with
 *    a slots bar and the allocation rows, and Cancel on a run asks first;
 *  - `/x claude` typed by the user starts at once, however full the queue is (SpawnAdmission);
 *  - a launch nobody clicked waits for an agent slot, 2nd in line, and Cancel ends the wait without starting it;
 *  - the fake behaves as tman up to 0.8.1: a waiter judges itself by the slot budget it STARTED with.
 *    Raising `agentsSlots` mid-wait therefore admits nothing by itself, and the daemon re-takes the
 *    wait (a second booking, `<id>.1`, after the first one ended — the fake's holds.log shows it);
 *    "Retry now" does the same at once; and a cancelled wait offers "Start again".
 */

const ACTIVE = '.desktop-content:not(.hidden)';
const instance = process.env.BEAGLE_E2E_INSTANCE ?? 'e2e';
const stateDir = path.resolve(__dirname, '..', '.fake-tman', instance);
const scenario = path.join(stateDir, 'scenario.json');
const holdsLog = path.join(stateDir, 'holds.log');

/** The fake's scenario: a full `agents` queue with `slots` in its budget (one held, one waiting ahead). */
function writeScenario(slots: number, admitDelayMs = 8_000): void {
  fs.writeFileSync(scenario, JSON.stringify({ agentsFull: true, agentsSlots: slots, admitDelayMs }));
}

interface HoldEvent { event: 'hold' | 'admitted' | 'ended'; id: string; bthold?: string; budget?: number }

/** What happened to the fake's holds, in order. */
function holdEvents(): HoldEvent[] {
  try {
    return fs.readFileSync(holdsLog, 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l) as HoldEvent);
  } catch {
    return [];
  }
}

/**
 * Types an agent command that reaches the daemon as a launch no click is behind (`launch` without `byUser`: what an
 * operation re-run after a replace sends), which waits for its slot. The same line typed plainly is the user's own and
 * never waits. Only the marker is added on its way out; the daemon decides as it always does.
 */
async function typeUnclickedLaunch(page: Page, line: string): Promise<void> {
  await page.evaluate(() => {
    const proto = WebSocket.prototype;
    const send = proto.send;
    proto.send = function (this: WebSocket, data: Parameters<WebSocket['send']>[0]) {
      if (typeof data === 'string' && data.includes('"process:spawn"')) {
        const message = JSON.parse(data);
        if (message.type === 'process:spawn' && message.payload?.command === 'claude') {
          proto.send = send;
          message.payload.launch = 'rerun';
          return send.call(this, JSON.stringify(message));
        }
      }
      return send.call(this, data);
    };
  });
  await textarea(page).fill(line);
  await textarea(page).press('Enter');
}

/** Types an agent command and waits for its block to wait for a slot, 2nd in line; returns the strip and its allocation id. */
async function startWaitingAgent(page: Page) {
  await openFleetLens(page);
  // The host's line in the lens says the agents queue is full (its one slot used) once the daemon has
  // polled the fake. (The lens draws one line per host; its words are the line's label.)
  await expect(page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"]'))
    .toHaveAttribute('aria-label', /agents 1 of 1/, { timeout: POLL_BUDGET });
  const before = await page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`).count();
  // `claude` is the mock here (BEAGLE_CLAUDE_PATH, AiCliOverride); the box's own is never started.
  await typeUnclickedLaunch(page, '/x claude --version');
  await expect(page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`)).toHaveCount(before + 1, { timeout: 30_000 });
  const block = page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`).filter({ has: page.locator('[data-testid="pty-slot-wait"]') }).last();
  const executionId = await block.getAttribute('data-execution-id');
  expect(executionId).toBeTruthy();
  const pinned = page.locator(`${ACTIVE} .execution-block[data-execution-id="${executionId}"]`);
  const wait = pinned.getByTestId('pty-slot-wait');
  await expect(wait.getByTestId('pty-slot-wait-text'))
    .toHaveText('Waiting for an agent slot · 2nd in line on e2e-box', { timeout: POLL_BUDGET });
  const allocationId = (await wait.getAttribute('data-allocation-id'))!;
  expect(allocationId).toBeTruthy();
  return { block: pinned, wait, allocationId };
}

/** The daemon polls this host's tman every 5s while it aggregates (60s otherwise). */
const POLL_BUDGET = 90_000;

/** The left rail's Fleet lens: the fleet's lines and leases (it moved there from the dock). */
async function openFleetLens(page: Page): Promise<void> {
  const lens = page.getByTestId('fleet-lens');
  if (!(await lens.isVisible().catch(() => false))) {
    await page.getByTestId('rail-lenses').getByRole('tab', { name: /Fleet/ }).click();
    await expect(lens).toBeVisible({ timeout: 5_000 });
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

  test.beforeAll(async ({ localPage }) => {
    test.skip(!fs.existsSync(stateDir),
      `no fake tman state at ${stateDir}: start the backend with -FakeTman (backend-e2e does)`);
    // The gate is this host's: on a WSL desktop an earlier spec left in front, claude starts at once and nothing waits.
    test.setTimeout(90_000);
    await resetAppState(localPage);
    fs.writeFileSync(scenario, JSON.stringify({ agentsFull: true }));
  });

  test.afterAll(() => {
    // Back to "no tman", so the next spec's claude is not gated; live holds are the daemon's to end.
    fs.rmSync(scenario, { force: true });
    fs.rmSync(path.join(stateDir, 'ended.json'), { force: true });
    fs.rmSync(holdsLog, { force: true });
  });

  test('the Fleet panel opens from the go-to overlay and the rail Fleet lens, and shows the host and its bookings', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 60_000);

    // The Fleet lens's lines appear once the daemon answers fleet.allocation: one line per host,
    // whose agents column says the queue is full once the daemon has polled the fake, and whose
    // sparklines draw what the fake reports in use (booked 2 + 0.5 unattributed of 8 cores).
    await openFleetLens(page);
    const line = page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"]');
    await expect(line.getByTestId('dock-fleet-agents')).toHaveText('1', { timeout: POLL_BUDGET });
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

    // From the rail's Fleet lens.
    await openFleetLens(page);
    await page.getByTestId('dock-fleet-open').click();
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(card).toBeVisible();
    await closePanel(page);

    // From the host's own line, by keyboard: the panel opens at that host, its card focused.
    await openFleetLens(page);
    await line.focus();
    await page.keyboard.press('Enter');
    await expect(panel).toBeVisible({ timeout: 5_000 });
    await expect(card).toHaveAttribute('data-focused', 'true');
    await expect(card).toBeFocused();
    await closePanel(page);
  });

  test('an agent the user types starts at once, with every slot taken', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 60_000);
    writeScenario(1);
    await openFleetLens(page);
    await expect(page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"]'))
      .toHaveAttribute('aria-label', /agents 1 of 1/, { timeout: POLL_BUDGET });
    const known = holdEvents().length;
    /** What happened to this agent's booking (an earlier test's may still be ending). */
    const booking = () => holdEvents().slice(known).find((e) => e.event === 'hold')?.id;
    const mine = () => holdEvents().slice(known).filter((e) => e.id === booking()).map((e) => e.event);
    // Every wait the daemon announces from here on, however short.
    await page.evaluate(async () => {
      const { on } = (await import('/src/lib/stores/messages.ts' as string)) as { on: (t: string, h: () => void) => () => void };
      const w = window as unknown as { __slotWaits: number; __slotWaitsOff: () => void };
      w.__slotWaits = 0;
      w.__slotWaitsOff = on('process:slotWaiting', () => { w.__slotWaits++; });
    });

    // The mock stays until it is told to go, so its hold is seen while it runs.
    await textarea(page).fill('/x claude');
    await textarea(page).press('Enter');
    const block = page.locator(`${ACTIVE} .execution-block`).last();
    await expect(block).toContainText('Mock Claude interactive', { timeout: 30_000 });
    // It runs while its booking is still in line: neither admitted, nor ended (which would also let an agent start).
    await expect.poll(mine, { timeout: 15_000 }).toEqual(['hold']);
    // The log hears of a killed booking only at the next poll, so ask its process.
    const held = JSON.parse(fs.readFileSync(path.join(stateDir, 'holds', `${booking()}.json`), 'utf8')) as { pid: number };
    expect(() => process.kill(held.pid, 0), 'the booking is held while the agent runs').not.toThrow();
    const waits = await page.evaluate(() => {
      const w = window as unknown as { __slotWaits: number; __slotWaitsOff: () => void };
      w.__slotWaitsOff();
      return w.__slotWaits;
    });
    expect(waits).toBe(0);

    await block.locator('.xterm-helper-textarea').focus();
    await page.keyboard.type('/exit');
    await page.keyboard.press('Enter');
    await expect(block).toContainText('Bye.', { timeout: 15_000 });
    await expect.poll(mine, { timeout: 30_000 }).toContain('ended');
  });

  test('an agent waits for its slot, and Cancel ends the wait without starting it', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET + 60_000);
    // The gate reads the last poll: wait until the daemon has seen the full queue.
    await openFleetLens(page);
    await expect(page.locator('[data-testid="dock-fleet-host"][data-host="e2e-box"] [data-testid="dock-fleet-agents"]'))
      .toHaveText('1', { timeout: POLL_BUDGET });

    const before = await page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`).count();
    await typeUnclickedLaunch(page, '/x claude');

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
  test('slots added mid-wait: the daemon re-takes the stale wait, says so, and the agent starts', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET * 2 + 60_000);
    writeScenario(1);
    const { block, wait, allocationId } = await startWaitingAgent(page);

    // The user raises the budget. The waiter judges itself by the budget it started with, so only the
    // daemon's re-take (after the grace) can admit it.
    writeScenario(3);
    await expect(wait.getByTestId('pty-slot-wait-text')).toHaveText('Slots were added on e2e-box — starting', { timeout: POLL_BUDGET });
    await expect(block.getByTestId('pty-slot-wait')).toHaveCount(0, { timeout: 30_000 });
    await expect(block).not.toContainText('did not start');

    // The first booking was ended and never admitted; a second one under the same allocation was.
    // (That the old one is ended BEFORE the new one is booked is pinned by SlotRetakeTests.)
    await expect.poll(() => holdEvents().some((e) => e.event === 'ended' && e.bthold === allocationId), { timeout: 15_000 }).toBe(true);
    const events = holdEvents();
    const second = events.findIndex((e) => e.event === 'hold' && e.bthold === `${allocationId}.1`);
    const admitted = events.findIndex((e) => e.event === 'admitted' && e.bthold === `${allocationId}.1`);
    expect(second, JSON.stringify(events)).toBeGreaterThanOrEqual(0);
    expect(admitted).toBeGreaterThan(second);
    expect(events.some((e) => e.event === 'admitted' && e.bthold === allocationId)).toBe(false);
  });

  test('Retry now keeps the place when there is no room, and re-takes the wait at once when there is', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET * 2 + 60_000);
    writeScenario(1);
    const { block, wait, allocationId } = await startWaitingAgent(page);

    await wait.getByTestId('pty-slot-retry').click();
    await expect(wait.getByTestId('pty-slot-retry-note')).toHaveText('No free slot yet on e2e-box — kept its place (2nd in line)', { timeout: 30_000 });
    expect(holdEvents().some((e) => e.bthold === `${allocationId}.1`)).toBe(false);

    // Slots added and the user knows it: no grace, the daemon books again now.
    writeScenario(3);
    await wait.getByTestId('pty-slot-retry').click();
    await expect(wait.getByTestId('pty-slot-wait-text')).toHaveText('Retried on e2e-box — starting', { timeout: 15_000 });
    await expect(block.getByTestId('pty-slot-wait')).toHaveCount(0, { timeout: 30_000 });
    await expect(block).not.toContainText('did not start');
    expect(holdEvents().some((e) => e.event === 'admitted' && e.bthold === `${allocationId}.1`)).toBe(true);
  });

  test('a cancelled wait offers Start again, which waits for a slot again, after a desktop switch too', async ({ localPage: page }) => {
    test.setTimeout(POLL_BUDGET * 2 + 60_000);
    writeScenario(1);
    const { block, wait, allocationId } = await startWaitingAgent(page);
    await wait.getByTestId('pty-slot-cancel').click();
    await expect(block).toContainText('Cancelled while waiting for an agent slot; claude did not start', { timeout: 15_000 });
    const startAgain = block.getByTestId('pty-slot-start-again');
    await expect(startAgain).toBeVisible();

    // The note lives on the execution in the store: away and back, it is still there. The desktops are
    // listed under the rail's Desktops lens (the wait was read from its Fleet lens).
    await selectSessionsLens(page);
    const activeIndex = await tabs(page).evaluateAll((els) => els.findIndex((e) => e.classList.contains('active')));
    expect(activeIndex).toBeGreaterThanOrEqual(0);
    await addDesktop(page);
    await tabs(page).nth(activeIndex).click();
    await expect(startAgain).toBeVisible({ timeout: 10_000 });

    const waitsBefore = await page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`).count();
    await startAgain.click();
    // The cancelled block goes; a fresh one waits for a slot like any spawn, under a new allocation.
    await expect(block).toHaveCount(0, { timeout: 10_000 });
    await expect(page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`)).toHaveCount(waitsBefore + 1, { timeout: 30_000 });
    const again = page.locator(`${ACTIVE} .exec-slot:not(.parked) [data-testid="pty-slot-wait"]`).last();
    await expect(again.getByTestId('pty-slot-wait-text'))
      .toHaveText('Waiting for an agent slot · 2nd in line on e2e-box', { timeout: POLL_BUDGET });
    expect(await again.getAttribute('data-allocation-id')).not.toBe(allocationId);

    // Clean up: give the place up again.
    await again.getByTestId('pty-slot-cancel').click();
    await expect(page.locator(`${ACTIVE} [data-testid="pty-slot-wait"]`)).toHaveCount(waitsBefore, { timeout: 15_000 });
  });
});
