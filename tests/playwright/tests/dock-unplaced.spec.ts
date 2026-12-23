// e2e: linux
/**
 * A terminal that is running but that no desktop shows is an item of the dock, where it can be shown as a pane or
 * ended — "background work never fully leaves the UI" (docs/design/process-model §2.5).
 *
 * The daemon decides which terminals those are (`process.unplaced`, PaneRpcTests pins the rule); this proves the whole
 * path: a terminal spawned through the window's own spawn message but recorded on no desktop (what a tmux split with no
 * window holding the leader, or a terminal a script started, leaves behind) is drawn once its grace period is over;
 * pressing it makes it a live pane on the ACTIVE desktop only, and it leaves the dock; "End…" stops one and its item goes.
 *
 * And that nothing ordinary ends up there: not what a user leaves behind by reloading, closing or shutting down a desktop,
 * and not what one browser test leaves for the next (the reset ends every terminal of a test instance, `sm.resetForTests`).
 */

import { test, expect, type Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { answerShutdown, closeAllSessions, desktopSidebar, textarea, tabs, addDesktop, showDock, workItems, workMenu } from '../fixtures';
import { unfoldDock } from '../fixtures/dock';
import { DockBench } from '../fixtures/dock-acts';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

const active = '.desktop-content:not(.hidden)';
const dock = (page: Page) => page.locator('aside.dock-sidebar');
const itemOf = (page: Page, processId: string) => workItems(page).and(page.locator(`[data-process-id="terminal:${processId}"]`));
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
  await showDock(page);
}

/** The item for a process, once the daemon lists it (a new terminal is given 10s to be recorded first). */
async function expectListed(page: Page, processId: string) {
  const row = itemOf(page, processId);
  await expect.poll(async () => { await refreshUnplaced(page); return row.count(); }, {
    timeout: 45_000, intervals: [2_000], message: `${processId} never appeared in the dock`,
  }).toBe(1);
  return row;
}

/** Every terminal the window lists as shown by no desktop. */
async function unplacedIds(page: Page): Promise<string[]> {
  await refreshUnplaced(page);
  return page.evaluate(async () => {
    const m = (await import('/src/lib/stores/unplaced.svelte.ts' as string)) as { unplacedStore: { hosts: Array<{ processes: Array<{ processId: string }> }> } };
    return m.unplacedStore.hosts.flatMap((h) => h.processes.map((p) => p.processId));
  });
}

/**
 * The terminals nobody shows, once every terminal started before this call has had its grace period: a new one is
 * left on no desktop on purpose, and when it is listed so is any older one. Ends it again and leaves it out.
 */
async function leftovers(page: Page): Promise<string[]> {
  const witness = await spawnUnplaced(page, 'witness');
  await expect.poll(() => unplacedIds(page), { timeout: 45_000, intervals: [2_000], message: 'the witness was never listed' }).toContain(witness);
  const others = (await unplacedIds(page)).filter((id) => id !== witness);
  await page.evaluate(async (processId) => {
    const msgs = (await import('/src/lib/stores/messages.ts' as string)) as { send: (t: string, p: unknown) => void };
    const m = (await import('/src/lib/stores/unplaced.svelte.ts' as string)) as { unplacedStore: { hosts: Array<{ processes: Array<{ processId: string; sessionManagerId: string }> }> } };
    const listed = m.unplacedStore.hosts.flatMap((h) => h.processes).find((p) => p.processId === processId)!;
    msgs.send('process:kill', { processId, sessionManagerId: listed.sessionManagerId });
  }, witness);
  await expect.poll(() => unplacedIds(page), { timeout: 20_000, intervals: [1_000], message: 'the witness would not end' }).not.toContain(witness);
  return others;
}

/** Running on this machine, and not a zombie a parent has yet to collect. Only /proc says it. */
function alive(pid: number): boolean {
  try { return !/^State:\s+[ZX]/m.test(readFileSync(`/proc/${pid}/status`, 'utf8')); } catch { return false; }
}
const canSeePids = process.platform === 'linux';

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

test.describe('dock: terminals no desktop shows', () => {
  test.setTimeout(180_000);

  test('a running terminal no desktop shows is an item; pressing it makes it a pane here only; End stops one', async ({ browser }) => {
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

      // ---- its ring is the item's, never a frame around the whole dock ------------------------
      const ringBox = await row.locator('.state-ring').boundingBox();
      const rowBox = await row.boundingBox();
      expect(ringBox && rowBox).toBeTruthy();
      expect(ringBox!.height, 'the ring framed more than its item').toBeLessThanOrEqual(rowBox!.height + 2);
      expect(ringBox!.y, 'the ring is not its item\'s').toBeGreaterThanOrEqual(rowBox!.y - 2);

      // ---- Pressed: a live pane on THIS desktop, and out of the dock ------------------------
      await row.click();
      await expect.poll(async () => (await readTerminals(page)).some((t) => t.includes(`unplaced-${token}`)), {
        timeout: 30_000, message: 'the shown terminal never painted its screen on the active desktop',
      }).toBe(true);
      await refreshUnplaced(page);
      await expect(itemOf(page, shown)).toHaveCount(0, { timeout: 15_000 });

      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(processTabs(page)).toHaveCount(otherProcesses, { timeout: 10_000 });
      await tabs(page).nth(homeTab).click();
      await expect(tabs(page).nth(homeTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- End: stopped, and its item stays gone once the daemon is asked again -------------
      await openDock(page);
      const endRow = itemOf(page, ended);
      await workMenu(page, endRow, 'stop');
      await expect(endRow).toHaveCount(0, { timeout: 5_000 });
      await expect.poll(async () => {
        await refreshUnplaced(page);
        return itemOf(page, ended).count();
      }, { timeout: 20_000, intervals: [2_000], message: 'the ended terminal came back: it is still running' }).toBe(0);
    } finally {
      await context.close();
    }
  });

  test('a docked terminal that asks a question raises its ring on the put-away drawer; when it ends it stops asking and leaves by itself', async ({ browser }) => {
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

      // End it: the drawer stops asking. A killed terminal did not end cleanly, so its card stays, marked, until
      // somebody has had it in front of them; then it leaves by itself (stores/ended-leave.ts).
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
      await expect(page.locator('aside.dock-sidebar .state-ring[data-state="needs-input"]'), 'the ended terminal still asks for input')
        .toHaveCount(0, { timeout: 30_000 });
      await page.mouse.move(400, 300);
      await expect(card, 'the ended terminal stayed after it was seen').toHaveCount(0, { timeout: 20_000 });
    } finally {
      // The backend keeps the fold for the next page.
      await unfoldDock(page).catch(() => {});
      await context.close();
    }
  });

  test('reloading, closing a desktop and shutting it down leave no terminal behind on the dock', async ({ browser }) => {
    test.setTimeout(300_000);
    const context = await browser.newContext();
    const page = await context.newPage();
    try {
      await closeAllSessions();
      await installBackendSocketSeam(page);
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await addDesktop(page);
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const bench = new DockBench(page);

      // Both ways a terminal gets on a desktop: a block in the shell, and a pane of its own.
      await textarea(page).fill('/x bash --norc --noprofile');
      await textarea(page).press('Enter');
      const block = await bench.watchFocusedTerminal();
      const { term: tile } = await bench.addTile();
      const mine = [block, tile];
      const running = () => mine.map((t) => alive(t.pid));
      const name = (await tabs(page).nth(1).locator('.tab-name').textContent())!.trim();
      await waitForLayoutPersisted(page);

      await page.reload();
      await waitForRestoreSettled(page);
      await expect(tabs(page)).toHaveCount(2, { timeout: 30_000 });
      expect(await leftovers(page), 'after a reload').toEqual([]);
      if (canSeePids) expect(running(), 'a reload ends nothing').toEqual([true, true]);

      const tab = tabs(page).filter({ hasText: name });
      await tab.hover();
      await tab.locator('.tab-close').click({ force: true });
      await expect(tabs(page)).toHaveCount(1, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      expect(await leftovers(page), 'with the desktop closed: its terminals are in Detached, not on the dock').toEqual([]);
      if (canSeePids) expect(running(), 'closing a desktop ends nothing').toEqual([true, true]);

      const header = desktopSidebar(page).locator('.detached-header');
      await expect(header).toBeVisible({ timeout: 10_000 });
      if (await header.getAttribute('aria-expanded') === 'false') await header.click();
      const detached = desktopSidebar(page).locator('.detached-item').filter({ hasText: name });
      await detached.getByRole('button', { name: /^Shut down / }).click();
      await answerShutdown(page);
      await expect(detached).toHaveCount(0, { timeout: 30_000 });
      if (canSeePids) await expect.poll(running, { timeout: 20_000, message: 'shutting down ends both' }).toEqual([false, false]);
      expect(await leftovers(page), 'after the shutdown').toEqual([]);
    } finally {
      await context.close();
    }
  });

  test('the reset between two tests ends every terminal: the next window finds none of them', async ({ browser }) => {
    await closeAllSessions();
    const before = await browser.newContext();
    const first = await before.newPage();
    await installBackendSocketSeam(first);
    await first.goto('/?auto-session');
    await expect(textarea(first)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    const { term: tile } = await new DockBench(first).addTile();
    await spawnUnplaced(first, 'on no desktop');
    await waitForLayoutPersisted(first);
    await before.close();

    await closeAllSessions();
    if (canSeePids) await expect.poll(() => alive(tile.pid), { timeout: 10_000, message: 'the terminal outlived the reset' }).toBe(false);

    const after = await browser.newContext();
    const page = await after.newPage();
    try {
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      expect(await leftovers(page)).toEqual([]);
    } finally {
      await after.close();
    }
  });
});
