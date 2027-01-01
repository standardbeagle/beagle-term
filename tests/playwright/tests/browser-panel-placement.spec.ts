// e2e: linux
/**
 * A browser panel is placed like a terminal tile: it opens as a pane beside what is in front, docks
 * into the drawer (a card with its title and address) and comes back, floats as a modal and is
 * dismissed, moves to another desktop — and every one of those survives a reload. An agent drives
 * its page wherever it is, docked included.
 *
 * The unit layers pin each seam: the page store over a fake layout (browser-panels.test.ts), the
 * placement acts (pane-actions.test.ts), the row the daemon keeps (BrowserProcessRowTests) and a
 * shutdown that has nothing to stop for it (DesktopShutdownRpcTests). Only this proves the page is
 * laid over the pane that hosts it, that a dock or a modal never reloads it, and that a reload
 * brings the tile back where the layout has it.
 *
 * The page comes from a server this spec starts on 127.0.0.1, which the panel's loopback proxy can
 * reach. A second desktop exists throughout (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page } from '@playwright/test';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { closeAllSessions, textarea, tabs, addDesktop, statusMenu } from '../fixtures';

const active = '.desktop-content:not(.hidden)';
const dock = (page: Page) => page.locator('aside.dock-sidebar');
const slot = (page: Page, id: string) => page.locator(`${active} [data-testid="browser-slot"][data-panel-id="${id}"]`);
const pane = (page: Page, id: string) => page.locator(`${active} [data-testid="layout-pane"][data-process-id="${id}"]`);
const card = (page: Page, id: string) => dock(page).locator(`[data-testid="dock-card"][data-process-id="${id}"]`);

/** A placement under the panel header's ⋯ menu (PaneControls): the first item with `testId`. */
async function paneMenu(page: Page, id: string, testId: string): Promise<void> {
  await slot(page, id).getByTestId('pane-more').click();
  await page.locator(`[data-testid="pane-menu"] [data-testid="${testId}"]`).first().click();
}

async function openDock(page: Page): Promise<void> {
  if (!(await dock(page).isVisible())) await statusMenu(page, 'dock');
  await expect(dock(page)).toBeVisible({ timeout: 5_000 });
}

/** Opens a panel on the active desktop through the store the window's commands use. Returns its id. */
async function openPanel(page: Page, url: string): Promise<string> {
  return page.evaluate(async (address) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: { activeDesktopId: string | null } };
    const bp = (await import('/src/lib/stores/browser-panels.svelte.ts' as string)) as {
      browserPanelStore: { open(desktopId: string, url: string): Promise<{ id: string }> };
    };
    const desktopId = ds.desktopStore.activeDesktopId;
    if (!desktopId) throw new Error('no active desktop');
    return (await bp.browserPanelStore.open(desktopId, address)).id;
  }, url);
}

/** Runs a page command the way `bctl browser <cmd>` does. */
async function drive(page: Page, panelId: string, cmd: string, args: Record<string, unknown> = {}): Promise<unknown> {
  return page.evaluate(async ({ id, c, a }) => {
    const bp = (await import('/src/lib/stores/browser-panels.svelte.ts' as string)) as {
      browserPanelStore: { execute(command: { panelId: string; cmd: string; args: Record<string, unknown> }): Promise<unknown> };
    };
    return bp.browserPanelStore.execute({ panelId: id, cmd: c, args: a });
  }, { id: panelId, c: cmd, a: args });
}

/** A value the page keeps in memory: gone if the iframe is ever reloaded. */
const mark = (page: Page, id: string) => drive(page, id, 'eval', { expression: 'window.__mark = (window.__mark ?? 0) + 1' });
const markOf = async (page: Page, id: string) =>
  ((await drive(page, id, 'eval', { expression: 'window.__mark ?? 0' })) as { value?: unknown }).value;

test.describe('a browser panel is placed like a terminal tile', () => {
  test.setTimeout(240_000);

  let server: Server;
  let port = 0;

  test.beforeAll(async () => {
    server = createServer((_req, res) => {
      res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
      res.end('<!doctype html><title>Placed page</title><h1>placed page</h1>');
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    port = (server.address() as AddressInfo).port;
  });

  test.afterAll(async () => {
    await new Promise<void>((resolve) => server.close(() => resolve()));
  });

  test('a command the page took with it when it reloaded is told so, and the new page answers', async ({ page }) => {
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const id = await openPanel(page, `http://127.0.0.1:${port}/`);
      await expect.poll(() => drive(page, id, 'text', { selector: 'h1' }).catch(() => null), { timeout: 30_000 }).toMatchObject({ text: 'placed page' });
      await mark(page, id);

      // The page says that it has a command before it answers it; the window relies on that order.
      await page.evaluate(() => {
        const heard: unknown[] = ((window as unknown as { __heard: unknown[] }).__heard = []);
        window.addEventListener('message', (e) => {
          if (e.data?.__bt === 1 && ('got' in e.data || 'id' in e.data)) heard.push('got' in e.data ? 'has it' : 'answers');
        });
      });
      await drive(page, id, 'text', { selector: 'h1' });
      expect(await page.evaluate(() => (window as unknown as { __heard: unknown[] }).__heard)).toEqual(['has it', 'answers']);

      // Never answers; the page's own limit is far off, so only the reload can end it.
      const lost = drive(page, id, 'eval', { expression: 'new Promise(() => {})', timeoutMs: 200_000 }).then(() => 'answered', (e: Error) => e.message);
      await drive(page, id, 'reload');
      expect(await lost).toContain('The page was replaced before it answered');
      expect(await markOf(page, id)).toBe(0);
    } finally {
      await closeAllSessions();
    }
  });

  test('a narrow page keeps an address that can be read, and its close button inside', async ({ page }) => {
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const id = await openPanel(page, `http://127.0.0.1:${port}/`);
      const panel = slot(page, id).getByTestId('browser-panel');
      await expect(panel).toBeVisible({ timeout: 15_000 });
      for (const width of [400, 320, 295]) {
        await panel.evaluate((e, w) => { (e as HTMLElement).style.width = `${w}px`; }, width);
        const [box, address, close] = await Promise.all([panel, panel.getByLabel('Address'), panel.getByTestId('browser-panel-close')]
          .map(async (l) => (await l.boundingBox())!));
        expect(address.width, `the address at ${width} px`).toBeGreaterThan(110);
        expect(address.y, `a row of its own, under the buttons, at ${width} px`).toBeGreaterThanOrEqual(close.y + close.height);
        const gap = box.x + box.width - (close.x + close.width);
        expect(gap, `the close button ends the row at ${width} px`).toBeGreaterThanOrEqual(0);
        expect(gap, `the close button ends the row at ${width} px`).toBeLessThan(12);
      }
    } finally {
      await closeAllSessions();
    }
  });

  test('pane, dock, modal and another desktop, each surviving a reload, drivable throughout', async ({ page }) => {
    const url = `http://127.0.0.1:${port}/`;
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const mainTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- opens as a pane beside the shell, which keeps the keyboard -------------------------
      const id = await openPanel(page, url);
      await expect(pane(page, id)).toBeVisible({ timeout: 30_000 });
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'pane');
      await expect(slot(page, id).frameLocator('iframe.page').getByRole('heading', { name: 'placed page' })).toBeVisible({ timeout: 30_000 });
      await mark(page, id);

      // ---- docks: a card with its title and address; still driven; never reloaded ---------------
      await slot(page, id).getByTestId('pane-dock').click();
      await openDock(page);
      await expect(card(page, id)).toBeVisible({ timeout: 10_000 });
      await expect(card(page, id).getByTestId('dock-browser-url')).toHaveText(url);
      await expect(card(page, id).getByTestId('dock-lead')).toHaveText('Placed page', { timeout: 10_000 });
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'park');
      await expect(pane(page, id)).toHaveCount(0);
      expect(await drive(page, id, 'text', { selector: 'h1' })).toMatchObject({ panelId: id });
      expect(await markOf(page, id)).toBe(1);

      // ---- docked survives a reload ----------------------------------------------------------
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await openDock(page);
      await expect(card(page, id)).toBeVisible({ timeout: 30_000 });
      await expect.poll(() => drive(page, id, 'text', { selector: 'h1' }).then(() => true, () => false), { timeout: 30_000 }).toBe(true);

      // ---- back from the dock: in front, on its own (an undock adds no pane beside the front) ---
      await card(page, id).locator('.dock-restore').click();
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'pane', { timeout: 10_000 });
      await expect(card(page, id)).toHaveCount(0);
      await expect(page.locator(`${active} [data-testid="split-panes"]`)).toHaveCount(0);
      await expect(slot(page, id).frameLocator('iframe.page').getByRole('heading', { name: 'placed page' })).toBeVisible({ timeout: 10_000 });
      await mark(page, id);

      // ---- a modal over the desktop: the pane holds its place; Escape takes it back -----------
      await paneMenu(page, id, 'pane-modal');
      await expect(page.locator(`${active} [data-testid="browser-modal"]`)).toBeVisible();
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'modal');
      await expect(page.locator(`${active} [data-testid="browser-modal-placeholder"]`)).toBeVisible();
      await page.locator(`${active} [data-testid="browser-modal"]`).click({ position: { x: 5, y: 5 } });
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'pane');
      expect(await markOf(page, id)).toBe(1);

      // ---- beside what is in front, then on its own again --------------------------------------
      await paneMenu(page, id, 'pane-split');
      await expect(pane(page, id)).toBeVisible({ timeout: 10_000 });
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'pane');
      await paneMenu(page, id, 'pane-split');
      await expect(page.locator(`${active} [data-testid="split-panes"]`)).toHaveCount(0, { timeout: 10_000 });
      await expect(slot(page, id)).toHaveAttribute('data-placement', 'pane');
      expect(await markOf(page, id)).toBe(1);

      // ---- moves to the other desktop, and stays there across a reload -------------------------
      await paneMenu(page, id, 'pane-move-to');
      await expect(slot(page, id)).toHaveCount(0, { timeout: 10_000 });
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(slot(page, id)).toHaveCount(1, { timeout: 30_000 });
      await page.reload();
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      await tabs(page).nth(otherTab).click();
      await expect(slot(page, id)).toHaveCount(1, { timeout: 30_000 });
      await tabs(page).nth(mainTab).click();
      await expect(slot(page, id)).toHaveCount(0);

      // ---- tidy ------------------------------------------------------------------------------
      // After the reload the other desktop's shell is in front and the page is parked behind it, so its
      // Close is not on screen: close it the way that button does.
      await tabs(page).nth(otherTab).click();
      await page.evaluate(async (panelId) => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: { activeDesktopId: string | null; killProcess(desktopId: string, processId: string): void };
        };
        ds.desktopStore.killProcess(ds.desktopStore.activeDesktopId!, panelId);
      }, id);
      await expect(slot(page, id)).toHaveCount(0, { timeout: 10_000 });
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });
  test('a page beside terminals is a real pane, and its ✕ removes only it: the rest keep their places', async ({ page }) => {
    const url = `http://127.0.0.1:${port}/`;
    const panes = page.locator(`${active} [data-testid="split-panes"]`);
    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const mainTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });

      // ---- beside the shell it is a live pane with its page, never a 200px strip of its address --
      const a = await openPanel(page, url);
      await expect(pane(page, a)).toBeVisible({ timeout: 30_000 });
      await expect(pane(page, a)).toHaveAttribute('data-pane-mode', 'live', { timeout: 10_000 });
      await expect(slot(page, a)).toHaveAttribute('data-placement', 'pane');
      // Its box animates to its size; a strip was 200px.
      await expect.poll(async () => (await pane(page, a).boundingBox())!.width, { timeout: 5_000 }).toBeGreaterThan(300);

      // ---- three pages, the shell put away in the dock: what the user had ---------------------
      const b = await openPanel(page, url);
      const c = await openPanel(page, url);
      await expect(panes).toHaveAttribute('data-pane-count', '4', { timeout: 30_000 });
      await page.evaluate(async () => {
        const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
          desktopStore: {
            activeDesktop: { id: string; processes: Array<{ id: string; type: string }> } | null;
            dockProcess(desktopId: string, processId: string): void;
          };
        };
        const d = ds.desktopStore.activeDesktop!;
        const shell = d.processes.find((p) => p.type === 'powershell')!;
        ds.desktopStore.dockProcess(d.id, shell.id);
      });
      await expect(panes).toHaveAttribute('data-pane-count', '3', { timeout: 10_000 });
      // The last page is the focused one when its ✕ is pressed.
      await pane(page, c).getByTestId('pane-title').click();
      await expect(pane(page, c).locator('.pane')).toHaveClass(/focused/, { timeout: 5_000 });

      const order = async () => (await Promise.all([a, b].map(async (id) => ({ id, x: (await pane(page, id).boundingBox())!.x }))))
        .sort((p, q) => p.x - q.x).map((p) => p.id);
      const before = await order();
      const sidebar = await page.locator('nav.sidebar').first().boundingBox();
      const dockBefore = await dock(page).boundingBox();

      await slot(page, c).getByRole('button', { name: 'Close panel' }).click();
      await expect(slot(page, c)).toHaveCount(0, { timeout: 10_000 });

      // Only that pane went: the other two are still a layout, in the same order, and nothing
      // else on screen moved. The front used to go to the docked shell, which hid the layout.
      await expect(panes).toHaveAttribute('data-pane-count', '2', { timeout: 10_000 });
      await expect(pane(page, a)).toBeVisible();
      await expect(pane(page, b)).toBeVisible();
      expect(await order()).toEqual(before);
      expect(await page.locator('nav.sidebar').first().boundingBox()).toEqual(sidebar);
      expect(await dock(page).boundingBox()).toEqual(dockBefore);
    } finally {
      await closeAllSessions().catch(() => {});
    }
  });
});
