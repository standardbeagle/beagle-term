// e2e: windows: not yet tried on Linux
/**
 * A surface's `open` buttons, pressed in the real window (docs/features/surfaces.md, Actions).
 *
 * They used to do nothing for a path: `SurfaceCard.press` opened only an http(s) target and returned
 * silently for anything else, so a contact sheet an agent posted with "Open contact-sheet.png" was a
 * dead button. Now a path on the posting terminal's host opens in the window's viewer through that
 * terminal, a web address goes through the page opener, and a target that is neither is an error on
 * the card (`surface-open.ts`; the matrix is pinned in surface-open.test.ts). Only this proves a
 * real `bctl surface post` reaches a card whose buttons do those things.
 *
 * No real browser is launched: an init script answers `browser:openExternal` in the page and records
 * it (as browser-open-target.spec.ts does). `bctl` is the tmux shim under another name (see
 * process-messaging.spec.ts). A second desktop exists throughout and must gain no viewer
 * (`.claude/rules/test-multi-desktop.md`).
 */

import { test, expect, type Page, type Locator } from '@playwright/test';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, tabs, addDesktop } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const terminals = (page: Page) => page.locator(`${active} .inline-pty .xterm`);
const viewer = (page: Page) => page.locator(`${active} .viewer-overlay`);
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

async function typeIn(page: Page, term: Locator, line: string): Promise<void> {
  await term.click({ position: { x: 20, y: 6 } });
  await term.locator('.xterm-helper-textarea').focus();
  await page.keyboard.type(line);
  await page.keyboard.press('Enter');
}

const openedExternally = (page: Page) =>
  page.evaluate(() => [...((window as unknown as { __openedExternally?: string[] }).__openedExternally ?? [])]);

test.describe('surface open actions', () => {
  test.setTimeout(240_000);

  test('a path opens in the viewer, a web address in the browser, and a bad target says why', async ({ browser }) => {
    const token = randomUUID().slice(0, 8);
    const id = `so-${token}`;
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-surface-open-${token}-`));
    const file = join(dir, `contact-sheet-${token}.md`);
    writeFileSync(file, `# Contact sheet ${token}\n\nThe file the button names.\n`);
    const url = `https://example.com/pull/${token}`;
    const actions = JSON.stringify([
      { id: 'file', label: 'Open the file', effect: { type: 'open', target: file } },
      { id: 'page', label: 'Open the PR', effect: { type: 'open', target: url } },
      { id: 'bad', label: 'Mail it', effect: { type: 'open', target: 'mailto:nobody@example.com' } }
    ]);
    const data = JSON.stringify({ markdown: `Contact sheet ${token}` });

    const context = await browser.newContext();
    await context.addInitScript(() => {
      const w = window as unknown as { __openedExternally: string[] };
      w.__openedExternally = [];
      const send = WebSocket.prototype.send;
      WebSocket.prototype.send = function (this: WebSocket, payload: Parameters<WebSocket['send']>[0]) {
        if (typeof payload === 'string' && payload.includes('"browser:openExternal"')) {
          try {
            const msg = JSON.parse(payload) as { type?: string; payload?: { url?: string; correlationId?: string } };
            if (msg.type === 'browser:openExternal') {
              w.__openedExternally.push(String(msg.payload?.url ?? ''));
              const reply = { type: 'browser:openExternal:result', payload: { url: msg.payload?.url, correlationId: msg.payload?.correlationId } };
              setTimeout(() => this.dispatchEvent(new MessageEvent('message', { data: JSON.stringify(reply) })), 0);
              return;
            }
          } catch { /* not ours: send it on */ }
        }
        return send.call(this, payload);
      };
    });
    const page = await context.newPage();

    try {
      await closeAllSessions();
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
      const mainTab = (await tabs(page).count()) - 1;
      await addDesktop(page);
      const otherTab = (await tabs(page).count()) - 1;
      await tabs(page).nth(mainTab).click();
      await expect(tabs(page).nth(mainTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      // ---- a terminal that posts the surface -------------------------------------------------
      const initial = await processTabs(page).count();
      const script = Buffer.from(
        `Write-Output 'poster-${token}'; $bc = Join-Path ([IO.Path]::GetTempPath()) 'bctl-${token}.exe'; `
        + `Copy-Item (Get-Command tmux -CommandType Application | Select-Object -First 1).Source $bc -Force; `
        + `$data = ${psQuote(data)}; $actions = ${psQuote(actions)}`,
        'utf16le').toString('base64');
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${script}`);
      await textarea(page).press('Enter');
      await expect.poll(() => processTabs(page).count(), { timeout: 30_000, message: 'the tile did not open' })
        .toBeGreaterThan(Math.max(initial, 1));
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'the tile never ran its script' })
        .toContain(`poster-${token}`);
      const term = terminals(page).last();
      await typeIn(page, term, `& $bc surface post ${id} --kind markdown --data $data --actions $actions; "post=$LASTEXITCODE"`);
      await expect.poll(() => screens(page), { timeout: 30_000, message: 'bctl surface post failed' }).toMatch(/post=0/);

      const card = page.locator(`${active} [data-testid="surface-${id}"]`);
      await expect(card, 'the surface was not drawn beside its terminal').toBeVisible({ timeout: 30_000 });

      // ---- a target that is neither a page nor a file: an error on the card, not nothing ------
      await card.getByRole('button', { name: 'Mail it' }).click();
      await expect(card.getByRole('alert')).toContainText('cannot be opened', { timeout: 10_000 });

      // ---- a web address: the page opener (the system browser, the default setting) ---------
      await card.getByRole('button', { name: 'Open the PR' }).click();
      await expect.poll(() => openedExternally(page), { timeout: 15_000 }).toEqual([url]);
      await expect(card.getByRole('alert')).toHaveCount(0);

      // ---- a path on the poster's host: the viewer, read through its terminal ----------------
      await card.getByRole('button', { name: 'Open the file' }).click();
      await expect(viewer(page), 'the path did not open in the viewer').toBeVisible({ timeout: 30_000 });
      await expect(viewer(page)).toContainText(`Contact sheet ${token}`, { timeout: 30_000 });
      await expect(card.getByRole('alert')).toHaveCount(0);

      // ---- the other desktop gained nothing ---------------------------------------------------
      await page.keyboard.press('Escape');
      await tabs(page).nth(otherTab).click();
      await expect(tabs(page).nth(otherTab)).toHaveClass(/active/, { timeout: 10_000 });
      await expect(viewer(page)).toHaveCount(0);
      await expect(page.locator(`${active} [data-testid="surface-${id}"]`)).toHaveCount(0);
      await tabs(page).nth(mainTab).click();

      await typeIn(page, terminals(page).last(), `& $bc surface close ${id}; Remove-Item $bc -ErrorAction SilentlyContinue`);
    } catch (error) {
      console.log(`[surface-open-action] terminals at failure:\n${(await screens(page).catch(() => '')).slice(-3000)}`);
      throw error;
    } finally {
      await context.close();
      await closeAllSessions().catch(() => {});
    }
  });
});
