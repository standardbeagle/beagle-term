// e2e: linux
/**
 * A command's panel takes its pane, and its command line is the tab beside it (model `pane-tabs`).
 *
 * The user's report: running `ai-usage --open` drew its page as a band above the terminal, the terminal squeezed
 * under it — "a soup sandwich". Now a program's panel (a surface posted with placement `panel`) is a tab of the
 * program's pane, in front, filling the pane; the program's terminal is the tab beside it. Any tab can be peeled
 * out into a panel of its own and put back, and every choice survives a reload.
 *
 * A fake program in a tile (a second desktop exists, so nothing here leans on there being only one) posts a
 * `frame` panel with bctl and keeps running:
 *
 *   1. the panel takes the pane: the tab bar shows the terminal's tab and the panel's, the panel in front and
 *      filling the pane, and the terminal's tab is the tile's own header (no second header under the tabs); one
 *      click (or Ctrl+Alt+O) switches;
 *   2. the CLI chosen, a reload keeps it in front (the tab record is the desktop's, kept by its daemon), and a
 *      second window shows the same tabs and follows each choice and a peel;
 *   3. ⇱ → Pane right peels the panel into a panel of its own beside the terminal; a reload keeps it; Put back
 *      makes it the pane's tab again, in front;
 *   3b. a web page the program opens beside itself joins the pane's tabs, in front, drawn by its own browser
 *      host, and its tab's × closes it in one press;
 *   4. at a phone size the bar is a plain segmented switch: no ⇱, no ×;
 *   5. the terminal tab's × closes its VIEW only: the panel stays as a panel of its own and the program keeps
 *      running on the dock; the panel's own × then closes the panel in one press.
 *
 * bctl is built from source (question-advance.spec.ts). Screenshots go to `test-results/pane-tabs-shots/`.
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { addDesktop, closeAllSessions, textarea } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const SHOTS = resolve(__dirname, '../../../test-results/pane-tabs-shots');

/** A usage page like ai-usage's: a heading and rows, tall enough to want the space. */
function usagePage(token: string): string {
  const rows = Array.from({ length: 30 }, (_, i) => `<tr><td>model-${i}</td><td>${(i * 37) % 1000} tokens</td></tr>`).join('');
  return `<h2 id="h">AI usage ${token}</h2><table>${rows}</table>`;
}

function writeFake(dir: string, bc: string, id: string, token: string, pageUrl: string): string {
  const data = join(dir, 'usage.json');
  writeFileSync(data, JSON.stringify({ html: usagePage(token) }));
  const f = join(dir, 'usage-fake');
  // Once told to (the spec writes `go`), it opens a web page beside itself, as a program opening its report would.
  writeFileSync(f, ['#!/bin/sh', `printf 'usage-cli-${token}\\n'`,
    `'${bc}' surface post ${id} --kind frame --placement panel --title 'AI usage' --data - < '${data}'`,
    `echo posted-${token}`,
    `while [ ! -f '${join(dir, 'go')}' ]; do sleep 0.3; done`,
    `'${bc}' open --panel '${pageUrl}' >/dev/null; echo opened-$?`,
    'while :; do sleep 60; done', ''].join('\n'));
  chmodSync(f, 0o755);
  return f;
}

const tabBar = (page: Page) => page.locator(`${active} [data-testid="pane-tabs"]`);
const tabOf = (page: Page, kind: 'cli' | 'surface' | 'process') => tabBar(page).locator(`[data-testid="pane-tab"][data-tab-kind="${kind}"]`);
const panelView = (page: Page) => page.locator(`${active} [data-testid="pane-panel-view"]`);
const panelHost = (page: Page) => page.locator(`${active} [data-testid="panel-host"]`);

test.describe('a command\'s panel takes its pane; its CLI is a tab', () => {
  test.setTimeout(300_000);
  // An action that cannot happen fails where it is, not as the whole test's timeout.
  test.use({ actionTimeout: 20_000 });
  const temps: TestTempDir[] = [];
  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
    // After the sessions: the program a terminal ran lives in it, or writes there.
    for (const d of temps.splice(0)) {
      try { d.dispose(); } catch { /* a program still exiting holds it on Windows; the run's root goes with the run */ }
    }
  });

  test('tabs, switch, reload, peel out, put back, phone switch, CLI × detaches, panel × closes', async ({ page }, testInfo) => {
    mkdirSync(SHOTS, { recursive: true });
    const token = randomUUID().slice(0, 8);
    const id = `usage-${token}`;
    const tmp = testTempDir('panetabs');
    temps.push(tmp);
    const dir = tmp.path;
    const bc = join(dir, 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    // The page the program opens: served here, on loopback, which the panel's proxy reaches.
    const server: Server = createServer((_req, res) => {
      res.writeHead(200, { 'content-type': 'text/html' });
      res.end(`<!doctype html><title>Report ${token}</title><h1 id="pg">report ${token}</h1>`);
    });
    await new Promise<void>((done) => server.listen(0, '127.0.0.1', done));
    const pageUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}/`;
    const fake = writeFake(dir, bc, id, token, pageUrl);
    const shoot = async (name: string) => {
      const path = join(SHOTS, `${name}.png`);
      await page.screenshot({ path }).catch(() => {});
      await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
    };
    const frameHeading = () => page.frameLocator(`${active} [data-testid="surface-${id}"] iframe`).locator('#h');

    await closeAllSessions();
    await page.setViewportSize({ width: 1500, height: 900 });
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    // Two desktops: the record is per desktop, and nothing may lean on there being one.
    await addDesktop(page);

    try {
      // A tile takes the front (the command bar then says so), so the command is typed, not run-and-waited.
      await textarea(page).fill(`/tile ${fake}`);
      await textarea(page).press('Enter');

      // ---- 1. the panel takes the pane; the CLI is the tab beside it ---------------------------------------------
      await expect(tabBar(page), 'no tab bar: the panel did not become its pane\'s tab').toBeVisible({ timeout: 45_000 });
      await expect(tabOf(page, 'surface')).toHaveAttribute('aria-selected', 'true');
      await expect(tabOf(page, 'surface')).toContainText('AI usage');
      await expect(tabOf(page, 'cli')).toHaveAttribute('aria-selected', 'false');
      // One header per command: the tile's own header IS its CLI tab, and none is left over the terminal.
      await expect(tabOf(page, 'cli'), 'the CLI tab does not name its command').toContainText('usage-fake');
      await expect(tabOf(page, 'cli').locator('[data-block-header]'), 'the tile header is not the CLI tab').toHaveCount(1);
      await expect(page.locator(`${active} [data-testid="pane-cli-view"] [data-block-header]`),
        'a second header sits under the tabs').toHaveCount(0);
      await expect(frameHeading()).toHaveText(`AI usage ${token}`, { timeout: 15_000 });
      // The group that draws the bar (an outer group around split panes draws none).
      const root = page.locator(`${active} [data-testid="pane-tabs-root"]:has(> [data-testid="pane-tabs"])`);
      const [rootBox, viewBox] = [await root.boundingBox(), await panelView(page).boundingBox()];
      expect(viewBox!.height, 'the panel did not get its pane').toBeGreaterThan(rootBox!.height * 0.85);
      await shoot('1-panel-takes-the-pane');
      // The page sits on the window's own background: no colour of a meter or a badge behind it.
      expect(await panelView(page).evaluate((v) => {
        const card = v.querySelector<HTMLElement>('section.surface');
        return card ? getComputedStyle(card).backgroundColor === getComputedStyle(v).backgroundColor : false;
      }), 'the panel is painted a colour that is not the window\'s background').toBe(true);

      // By its mark: the rest of this tab is the tile's own header, whose pieces and controls are its own.
      await tabOf(page, 'cli').locator('.glyph.own').click();
      await expect(tabOf(page, 'cli')).toHaveAttribute('aria-selected', 'true');
      await expect(panelView(page)).toHaveCount(0);
      // The tile's own × and its CLI tab's × are one act: its panels stay, the command runs on the dock.
      await expect(tabOf(page, 'cli').getByTestId('pane-tab-close'),
        'the tab\'s × would take its panels with it').toHaveAttribute('title', /panel stays/);
      await expect(tabOf(page, 'cli').getByTestId('pane-close'), 'the CLI tab has two ×').toBeHidden();
      // One button order on every tab: Move, then ×.
      for (const kind of ['cli', 'surface'] as const) {
        expect(await tabOf(page, kind).locator('[data-testid="pane-tab-peel"], [data-testid="pane-tab-close"]')
          .evaluateAll((els) => els.map((e) => e.getAttribute('data-testid')))).toEqual(['pane-tab-peel', 'pane-tab-close']);
      }
      // The terminal has the pane, not a two-line card at the top of it.
      await expect.poll(async () => (await page.locator(`${active} [data-testid="pane-cli-view"] .execution-block`).boundingBox())?.height ?? 0,
        { message: 'the CLI tab does not fill its pane' }).toBeGreaterThan(rootBox!.height * 0.85);
      expect(await tabOf(page, 'cli').locator('.piece.primary').evaluate((e) => e.scrollWidth - e.clientWidth),
        'the program name is cut off in its tab').toBeLessThanOrEqual(0);
      await shoot('1-cli-tab');
      await page.keyboard.press('Control+Alt+O');
      await expect(tabOf(page, 'surface')).toHaveAttribute('aria-selected', 'true');

      // ---- 2. the CLI chosen survives a reload -------------------------------------------------------------------
      await tabOf(page, 'cli').locator('.glyph.own').click();
      await expect(tabOf(page, 'cli')).toHaveAttribute('aria-selected', 'true');
      await page.reload();
      await expect(tabBar(page), 'the tab group did not come back').toBeVisible({ timeout: 60_000 });
      await expect(tabOf(page, 'surface')).toHaveCount(1);
      await expect(tabOf(page, 'cli'), 'a reload took the front back from the user').toHaveAttribute('aria-selected', 'true');
      // Nothing is recorded anew here, and the terminal still has its pane.
      const pane = (await root.boundingBox())!.height;
      await expect.poll(async () => (await page.locator(`${active} [data-testid="pane-cli-view"] .execution-block`).boundingBox())?.height ?? 0,
        { message: 'after a reload the CLI tab does not fill its pane', timeout: 15_000 }).toBeGreaterThan(pane * 0.85);

      // ---- 2b. a second window shows the same tabs: the desktop's daemon keeps them ------------------------------
      const second = await page.context().newPage();
      await second.setViewportSize({ width: 1500, height: 900 });
      await second.goto('/?auto-session');
      await expect(tabOf(second, 'cli'), 'the second window did not get the record').toHaveAttribute('aria-selected', 'true', { timeout: 60_000 });
      await tabOf(page, 'surface').locator('.label').click();
      await expect(tabOf(second, 'surface'), 'a tab chosen in one window did not move the other').toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });
      await tabOf(second, 'cli').locator('.glyph.own').click();
      await expect(tabOf(page, 'cli'), 'the first window did not follow').toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });

      // ---- 3. peel out, reload, put back -------------------------------------------------------------------------
      await tabOf(page, 'surface').hover();
      await tabOf(page, 'surface').getByTestId('pane-tab-peel').click();
      await page.getByTestId('pane-tab-peel-pane-right').click();
      await expect(panelHost(page), 'the peeled panel has no pane of its own').toBeVisible({ timeout: 10_000 });
      await expect(panelHost(page).locator(`[data-testid="surface-${id}"]`)).toHaveCount(1);
      await expect(tabBar(page), 'the peeled panel is still a tab too').toHaveCount(0);
      // One header: the panel's own bar names it; no pane title sits above it.
      await expect(panelHost(page).getByTestId('panel-host-bar')).toContainText('AI usage');
      await expect(page.locator(`${active} [data-testid="layout-pane"]:has([data-testid="panel-host"]) [data-testid="pane-title"]`),
        'the peeled panel has two headers').toHaveCount(0);
      // Its tabs, that is: where each window lays its panes out is still that window's own.
      await expect(tabBar(second), 'the second window still has the peeled panel as a tab').toHaveCount(0, { timeout: 15_000 });
      await second.close();
      // The command's pane shows what it printed, not a strip saying Idle; its peeled panel can leave again.
      await expect(page.locator(`${active} [data-testid="layout-pane"][data-pane-mode="live"]:has-text("usage-cli-${token}")`),
        'the command\'s pane does not show its earlier output').toBeVisible({ timeout: 10_000 });
      await expect(panelHost(page).getByTestId('panel-move')).toBeVisible();
      await expect(page.locator(`${active} [data-testid="layout-pane"]:has-text("usage-cli-${token}") [data-testid="panel-move"]`),
        'the command\'s pane has no Move').toBeVisible();
      // Both panes call the command one thing.
      await expect(page.locator(`${active} [data-testid="layout-pane"]:has-text("usage-cli-${token}") [data-block-header]`))
        .toContainText('usage-fake');
      await expect.poll(async () => (await page.locator(`${active} [data-testid="layout-pane"]:has-text("usage-cli-${token}") [data-block-header]`)
        .boundingBox())?.height ?? 0, { message: 'the command\'s header wrapped onto a second row' }).toBeLessThan(36);
      // Nothing sits under the output: no black strip in the pixels below the terminal's last row.
      expect(await page.locator(`${active} [data-testid="layout-pane"]:has-text("usage-cli-${token}") .xterm-viewport`)
        .evaluate((v) => getComputedStyle(v).backgroundColor)).toBe('rgba(0, 0, 0, 0)');
      // The name is whole in the command's header, not cut to "usa…".
      expect(await page.locator(`${active} [data-testid="layout-pane"]:has-text("usage-cli-${token}") [data-block-header] .piece.primary`)
        .evaluate((e) => e.scrollWidth - e.clientWidth), 'the program name is cut off').toBeLessThanOrEqual(0);
      await shoot('3-peeled-out');
      await page.reload();
      await expect(panelHost(page), 'the peeled panel did not survive a reload').toBeVisible({ timeout: 60_000 });
      await expect(frameHeading()).toHaveText(`AI usage ${token}`, { timeout: 30_000 });
      await panelHost(page).getByTestId('panel-put-back').click();
      await expect(panelHost(page)).toHaveCount(0, { timeout: 10_000 });
      await expect(tabOf(page, 'surface'), 'Put back did not bring it to the front').toHaveAttribute('aria-selected', 'true', { timeout: 10_000 });

      // ---- 3b. a page the program opens joins its tabs, in front, and closes in one press -------------------------
      writeFileSync(join(dir, 'go'), '');
      await expect(tabOf(page, 'process'), 'the page did not join the pane\'s tabs').toHaveCount(1, { timeout: 30_000 });
      await expect(tabOf(page, 'process')).toHaveAttribute('aria-selected', 'true');
      // A page is never reparented: it is laid over the host its pane offers (OverlayStack browserPlaced).
      await expect(panelView(page).getByTestId('browser-host'), 'the pane offers the page no host').toBeVisible({ timeout: 15_000 });
      await expect(page.locator(`${active} [data-testid="browser-host"]`), 'the page has a pane of its own as well').toHaveCount(1);
      const pagePanel = page.locator('[data-testid="browser-panel"]').first();
      await expect(pagePanel, 'the page is not drawn').toBeVisible({ timeout: 15_000 });
      await expect.poll(async () => {
        const [p, v] = [await pagePanel.boundingBox(), await panelView(page).boundingBox()];
        return !!p && !!v && Math.abs(p.x - v.x) < 4 && Math.abs(p.y - v.y) < 4 && p.width > v.width * 0.9;
      }, { message: 'the page is not laid over the pane\'s tab view', timeout: 10_000 }).toBe(true);
      await shoot('3b-page-joins-tabs');
      await tabOf(page, 'process').hover();
      await tabOf(page, 'process').getByTestId('pane-tab-close').click();
      await expect(tabOf(page, 'process'), 'the page took more than one press to close').toHaveCount(0, { timeout: 10_000 });
      await expect(tabOf(page, 'surface')).toHaveCount(1);
      // Its name, not its middle: a hovered tab draws its Move there.
      await tabOf(page, 'surface').locator('.label').click();

      // ---- 4. phone size: a segmented switch, nothing to peel or close ------------------------------------------
      await page.setViewportSize({ width: 390, height: 844 });
      await expect(tabBar(page)).toBeVisible({ timeout: 10_000 });
      await expect(tabOf(page, 'surface').getByTestId('pane-tab-peel')).toBeHidden();
      await expect(tabOf(page, 'surface').getByTestId('pane-tab-close')).toBeHidden();
      await tabOf(page, 'cli').click();
      await expect(tabOf(page, 'cli')).toHaveAttribute('aria-selected', 'true');
      await shoot('4-phone-switch');
      await tabOf(page, 'surface').click();
      await page.setViewportSize({ width: 1500, height: 900 });

      // ---- 5. the CLI's × detaches it; the panel's × closes the panel -------------------------------------------
      const close = tabOf(page, 'cli').getByTestId('pane-tab-close');
      await expect(close).toHaveAttribute('data-panel-close', '');
      await tabOf(page, 'cli').hover();
      await close.click();
      await expect(panelHost(page), 'closing the CLI tab lost the panel').toBeVisible({ timeout: 10_000 });
      await expect(page.locator('[data-testid="dock-card"]').filter({ hasText: 'usage-fake' }),
        'the program was not left running on the dock').toHaveCount(1, { timeout: 10_000 });
      await expect(panelHost(page).getByTestId('panel-host-from'), 'the panel does not say where its command went')
        .toContainText('on the dock');
      await expect(panelHost(page).getByTestId('panel-put-back')).toContainText('Bring back usage-fake');
      await expect(page.locator('[data-testid="dock-card"] [data-testid="dock-lead"]').filter({ hasText: 'usage-fake' }),
        'the dock card is not titled by the program').toHaveCount(1);
      await shoot('5-cli-detached');
      await expect(panelHost(page).getByTestId('panel-host-close')).toHaveAttribute('data-panel-close', '');
      await panelHost(page).getByTestId('panel-host-close').click();
      await expect(panelHost(page), 'the panel took more than one press to close').toHaveCount(0, { timeout: 10_000 });
      await expect(page.locator('[data-testid="dock-card"]').filter({ hasText: 'usage-fake' }),
        'closing the panel ended the program').toHaveCount(1);
    } catch (error) {
      await shoot('failure');
      throw error;
    } finally {
      server.close();
    }
  });
});
