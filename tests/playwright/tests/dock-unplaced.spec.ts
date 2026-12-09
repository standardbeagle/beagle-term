/**
 * The dock's Unplaced section: a terminal that is running but that no desktop shows is listed in
 * the drawer, where it can be shown as a pane or ended — "background work never fully leaves the
 * UI" (docs/design/process-model §2.5).
 *
 * The daemon decides which terminals those are (`process.unplaced`, PaneRpcTests pins the rule);
 * this proves the whole path: a terminal spawned through the window's own spawn message but
 * recorded on no desktop (what a tmux split with no window holding the leader, or a terminal a
 * script started, leaves behind) shows up under Unplaced once its grace period is over; "Show"
 * makes it a live pane on the ACTIVE desktop only, and it leaves the section; "End" stops one and
 * its row goes.
 */

import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const dock = (page: Page) => page.locator('aside.dock-sidebar');
const rows = (page: Page) => page.locator('[data-testid="dock-unplaced"] [data-testid="unplaced-row"]');
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');

/** Starts a pwsh that prints `marker`, through the page's bus, with no desktop row. Returns its process id. */
async function spawnUnplaced(page: Page, marker: string): Promise<string> {
  const script = Buffer.from(`Write-Output '${marker}'`, 'utf16le').toString('base64');
  return page.evaluate(async (encoded) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const msgs = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    const sm = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sm) throw new Error('no session manager on the active desktop');
    const correlationId = crypto.randomUUID();
    return await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('process:spawned never came')); }, 30_000);
      const off = msgs.on('process:spawned', (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer); off();
        resolve(String(p.processId ?? p.sessionId));
      });
      msgs.send('process:spawn', {
        sessionManagerId: sm, command: 'pwsh', args: ['-NoLogo', '-NoProfile', '-NoExit', '-EncodedCommand', encoded],
        cols: 100, rows: 30, correlationId, usePty: true
      });
    });
  }, script);
}

/** Asks every host again rather than waiting out the 15s poll. */
async function refreshUnplaced(page: Page): Promise<void> {
  await page.evaluate(async () => {
    const m = (await import('/src/lib/stores/unplaced.svelte.ts' as string)) as { unplacedStore: { refresh(): Promise<void> } };
    await m.unplacedStore.refresh();
  });
}

async function openDock(page: Page): Promise<void> {
  if (!(await dock(page).isVisible())) await page.locator('.status-btn.dock-toggle').click();
  await expect(dock(page)).toBeVisible({ timeout: 5_000 });
}

/** The row for a process, once the daemon lists it (a new terminal is given 10s to be recorded first). */
async function expectListed(page: Page, processId: string) {
  const row = rows(page).and(page.locator(`[data-process-id="${processId}"]`));
  await expect.poll(async () => { await refreshUnplaced(page); return row.count(); }, {
    timeout: 45_000, intervals: [2_000], message: `${processId} never appeared under Unplaced`,
  }).toBe(1);
  return row;
}

async function readTerminals(page: Page): Promise<string[]> {
  return page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
    const term = (el as HTMLElement & {
      __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } };
    }).__beagleXterm;
    if (!term) return '';
    const b = term.buffer.active;
    const out: string[] = [];
    for (let i = 0; i < b.length; i++) out.push(b.getLine(i)?.translateToString(true) ?? '');
    return out.join('\n');
  }), `${active} .inline-pty .xterm`);
}

test.describe('dock: Unplaced terminals', () => {
  test.setTimeout(180_000);

  test('a running terminal no desktop shows is listed; Show makes it a pane here only; End stops one', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    const page = await context.newPage();
    page.on('dialog', (d) => void d.accept());

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // A second desktop exists throughout and must gain nothing (test-multi-desktop).
      const homeTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      const otherProcesses = await processTabs(page).count();
      await tabs(page).nth(homeTab).click();
      await expect(tabs(page).nth(homeTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const shown = await spawnUnplaced(page, `unplaced-${token}`);
      const ended = await spawnUnplaced(page, `ended-${token}`);
      await openDock(page);

      // ---- listed, with its command line --------------------------------------------------
      const row = await expectListed(page, shown);
      await expect(row).toContainText('pwsh');
      await expectListed(page, ended);

      // ---- its ring is the row's, never a frame around the whole drawer ----------------------
      const ringBox = await row.locator('.state-ring').boundingBox();
      const rowBox = await row.boundingBox();
      const dockBox = await dock(page).boundingBox();
      expect(ringBox && rowBox && dockBox).toBeTruthy();
      expect(Math.abs(ringBox!.height - rowBox!.height), 'the ring is not its row\'s').toBeLessThan(2);
      expect(ringBox!.height, 'the row\'s ring framed the drawer').toBeLessThan(dockBox!.height / 2);

      // ---- Show: a live pane on THIS desktop, and out of the section ------------------------
      await row.getByRole('button', { name: 'Show' }).click();
      await expect.poll(async () => (await readTerminals(page)).some((t) => t.includes(`unplaced-${token}`)), {
        timeout: 30_000, message: 'the shown terminal never painted its screen on the active desktop',
      }).toBe(true);
      await refreshUnplaced(page);
      await expect(rows(page).and(page.locator(`[data-process-id="${shown}"]`))).toHaveCount(0, { timeout: 15_000 });

      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(processTabs(page)).toHaveCount(otherProcesses, { timeout: 10_000 });
      await tabs(page).nth(homeTab).click();
      await expect(tabs(page).nth(homeTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- End: stopped, and its row stays gone once the daemon is asked again -------------
      await openDock(page);
      const endRow = rows(page).and(page.locator(`[data-process-id="${ended}"]`));
      await endRow.getByRole('button', { name: 'End' }).click();
      await expect(endRow).toHaveCount(0, { timeout: 5_000 });
      await expect.poll(async () => {
        await refreshUnplaced(page);
        return rows(page).and(page.locator(`[data-process-id="${ended}"]`)).count();
      }, { timeout: 20_000, intervals: [2_000], message: 'the ended terminal came back: it is still running' }).toBe(0);
    } finally {
      await context.close();
    }
  });

  test('a docked terminal that asks a question raises its ring on the put-away drawer; when it ends the card says so and Clear removes it', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const context = await browser.newContext();
    const page = await context.newPage();
    const cards = page.locator('aside.dock-sidebar [data-testid="dock-card"]');

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // A tile that prints a marker and then asks a [y/N] question the daemon reads as needs-input.
      const before = await processTabs(page).count();
      const script = Buffer.from(`Write-Output 'asks-${token}'; Read-Host 'Continue? [y/N]'`, 'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
        .toBeGreaterThan(Math.max(before, 1));
      await expect.poll(async () => (await readTerminals(page)).some((t) => t.includes(`asks-${token}`)), { timeout: 30_000 })
        .toBe(true);
      const tileIndex = (await processTabs(page).count()) - 1;

      // Dock it, then put the drawer away to its strip of rings.
      await processTabs(page).nth(tileIndex).click({ button: 'right' });
      await page.locator('.context-menu .context-menu-item', { hasText: /Dock to right rail/ }).click();
      await openDock(page);
      await expect(cards).toHaveCount(1, { timeout: 10_000 });
      const processId = await cards.first().getAttribute('data-process-id');
      if (!(await dock(page).evaluate((el) => el.classList.contains('collapsed')))) {
        await page.getByRole('button', { name: 'Collapse dock' }).click();
      }
      await expect(dock(page)).toHaveClass(/collapsed/, { timeout: 5_000 });

      const ring = cards.and(page.locator(`[data-process-id="${processId}"]`)).locator('.state-ring');
      await expect(ring, 'the question never raised the ring').toHaveAttribute('data-state', 'needs-input', { timeout: 30_000 });

      // End it. The card stays and says so — an exited process keeps its card until it is cleared
      // (dock.svelte.ts: the rail is honest about what ended) — and stops asking for attention.
      await page.evaluate(async (id) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktop: { processes: Array<{ id: string; daemonProcessId?: string; sessionManagerId?: string }> } | null };
        };
        const msgs = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
        const p = ds.desktopStore.activeDesktop?.processes.find((x) => x.id === id);
        if (!p?.daemonProcessId) throw new Error(`no daemon process behind ${id}`);
        msgs.send('process:kill', { processId: p.daemonProcessId, sessionManagerId: p.sessionManagerId });
      }, processId);
      const card = cards.and(page.locator(`[data-process-id="${processId}"]`));
      await expect(card, 'the ended terminal was not shown as exited').toHaveClass(/exited/, { timeout: 30_000 });
      await expect(ring, 'the ended terminal still asks for input').not.toHaveAttribute('data-state', 'needs-input');

      // Clear: its card and ring leave the drawer.
      await page.getByRole('button', { name: 'Expand dock' }).click();
      await card.getByTestId('dock-clear').click();
      await expect(card, 'Clear left the ended terminal\'s card').toHaveCount(0, { timeout: 10_000 });
    } finally {
      await context.close();
    }
  });
});
