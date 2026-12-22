// e2e: linux
/**
 * Links in a desktop terminal, on the computer's own session server: the same three kinds the phone's terminal view
 * links (mobile-terminal-wrap.spec.ts), so the two stay at parity.
 *
 *  - a file path with `:line` opens the file in the viewer on the terminal's host (path-links.ts, resolved by the
 *    daemon's `process.resolvePath`);
 *  - a printed web address and an OSC 8 hyperlink are links (xterm's web-links addon and its `linkHandler`): the
 *    pointer over one shows the link cursor.
 *
 * terminal-path-links-wsl.spec.ts covers a path printed by a child in another directory; it needs WSL. This one runs
 * everywhere.
 */

import { test, expect, type Page } from '@playwright/test';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden) ';
const viewerLayer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);

/** Viewport pixel of the middle of the first cell of `needle` in the inline terminal showing it, or null. */
async function cellOf(page: Page, needle: string): Promise<{ x: number; y: number } | null> {
  return page.evaluate(({ selector, needle }) => {
    for (const el of [...document.querySelectorAll(selector)].reverse()) {
      const term = (el as HTMLElement & {
        __beagleXterm?: {
          cols: number; rows: number;
          buffer: { active: { length: number; viewportY: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } };
        };
      }).__beagleXterm;
      const screen = el.querySelector('.xterm-screen');
      if (!term || !screen) continue;
      const b = term.buffer.active;
      for (let i = b.length - 1; i >= 0; i--) {
        const col = b.getLine(i)?.translateToString(true).indexOf(needle) ?? -1;
        if (col < 0) continue;
        const row = i - b.viewportY;
        if (row < 0 || row >= term.rows) return null;
        const r = screen.getBoundingClientRect();
        const w = r.width / term.cols, h = r.height / term.rows;
        return { x: r.left + (col + 0.5) * w, y: r.top + (row + 0.5) * h };
      }
    }
    return null;
  }, { selector: `${active}.inline-pty .xterm`, needle });
}

/** Points at `needle` and reports whether xterm took it for a link (it shows the pointer cursor over one). */
async function isLinkAt(page: Page, needle: string): Promise<boolean> {
  const at = await cellOf(page, needle);
  if (!at) return false;
  await page.mouse.move(at.x + 4, at.y);
  await page.mouse.move(at.x + 8, at.y);
  return page.locator(`${active}.inline-pty .xterm-cursor-pointer`).count().then((n) => n > 0);
}

test.describe('desktop terminal links', () => {
  test.setTimeout(120_000);

  test('a printed path with its line opens the viewer; addresses and OSC 8 hyperlinks are links', async ({ page }) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-links-${token}-`));
    const note = join(dir, `note-${token}.md`).replace(/\\/g, '/');
    writeFileSync(note, `# found-${token}\nsecond line\n`);
    const script = join(dir, 'links.js');
    writeFileSync(script, [
      `process.stdout.write('file ${note}:2 here\\r\\n');`,
      `process.stdout.write('see https://example.com/desk-${token} now\\r\\n');`,
      `process.stdout.write('\\x1b]8;;https://example.org/osc-${token}\\x1b\\\\osclink-${token}\\x1b]8;;\\x1b\\\\ ok-${token}\\r\\n');`,
      'setInterval(() => {}, 1 << 30);',
      ''
    ].join('\n'));

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    await runCommand(page, `node '${script}'`);
    await expect(page.locator(`${active}.xterm`).filter({ hasText: `ok-${token}` }).first()).toBeVisible({ timeout: 30_000 });

    try {
      await expect.poll(() => isLinkAt(page, `https://example.com/desk-${token}`), { timeout: 10_000, message: 'the address is not a link' }).toBe(true);
      await expect.poll(() => isLinkAt(page, `osclink-${token}`), { timeout: 10_000, message: 'the OSC 8 hyperlink is not a link' }).toBe(true);

      let target: { x: number; y: number } | null = null;
      await expect.poll(async () => (target = await cellOf(page, `note-${token}.md`)) !== null,
        { timeout: 10_000, message: 'the path is not on screen' }).toBe(true);
      await page.mouse.move(target!.x + 4, target!.y);
      await page.mouse.move(target!.x + 8, target!.y);
      await page.mouse.click(target!.x + 8, target!.y);
      await expect(viewerLayer(page), 'the click opened no viewer').toBeVisible({ timeout: 15_000 });
      await expect(viewerLayer(page)).toContainText(`found-${token}`, { timeout: 15_000 });
    } finally {
      await page.keyboard.press('Escape').catch(() => {});
      await closeAllSessions();
    }
  });
});
