// e2e: windows: drives WSL
/**
 * A path a terminal prints opens the file the PROGRAM that printed it meant.
 *
 * An agent started in one directory and working in another (Claude Code launched from
 * ~/work/personal/story, working in ~/work/core/track) prints `docs/x.md` relative to where it
 * works, and tells the terminal nothing about it. Only the host can see where each process stands,
 * so the daemon resolves the click (`process.resolvePath`, PrintedPathResolverTests pins the rule)
 * from the cwd of every process under the terminal, deepest first. On WSL because that reads /proc.
 *
 * The shell sits in `start/`; a child `cd`s to `work/` and prints `docs/note-<token>.md`, which
 * exists only under `work/`. Resolved against the shell, the session or the window's guess, the
 * viewer would report it missing.
 */

import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import {
  waitForSession, resetAppState, closeAllSessions, textarea, xtermContainer, focusXterm,
  checkWslFixture, checkWslSessionServer, getDefaultWslDistro, isWindows,
} from '../fixtures';

const active = '.desktop-content:not(.hidden) ';
const viewerLayer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);

/** Viewport pixel of the middle of the first cell of `needle` in the last inline terminal, or null. */
async function cellOf(page: Page, needle: string): Promise<{ x: number; y: number } | null> {
  return page.evaluate(({ selector, needle }) => {
    const all = [...document.querySelectorAll(selector)];
    const el = all.at(-1) as (HTMLElement & {
      __beagleXterm?: {
        cols: number; rows: number;
        buffer: { active: { length: number; viewportY: number; getLine(i: number): { translateToString(trim?: boolean): string } | undefined } };
      };
    }) | undefined;
    const term = el?.__beagleXterm;
    const screen = el?.querySelector('.xterm-screen');
    if (!term || !screen) return null;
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
    return null;
  }, { selector: `${active}.inline-pty .xterm`, needle });
}

test.describe('terminal path links (WSL)', () => {
  let context: BrowserContext | undefined;
  let page: Page | undefined;
  let reason = '';

  test.beforeAll(async ({ browser }) => {
    if (!isWindows) { reason = 'WSL only runs on Windows'; return; }
    if (!(await checkWslFixture())) { reason = 'WSL not available'; return; }
    const distro = await getDefaultWslDistro();
    if (!distro) { reason = 'no WSL distro'; return; }
    if (!(await checkWslSessionServer())) { reason = 'WSL session server not deployed'; return; }
    // A fresh page restores every desktop the E2E daemons still hold, and resetAppState keeps the
    // FIRST tab: with a local Desktop 1 left by earlier specs it closed this WSL desktop ("Closed
    // \"Desktop 2\"") and `/x sh` ran on Windows ("'sh' was not found on the host's PATH").
    // Start from none, so this page's only desktop is the WSL one it connects.
    await closeAllSessions();
    context = await browser.newContext();
    page = await context.newPage();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`);
  });

  test.afterAll(async () => { await context?.close(); });

  test('a relative path a child process prints opens where that child is working', async () => {
    test.skip(!page, reason);
    test.setTimeout(120_000);
    const p = page!;
    await resetAppState(p);
    const token = randomUUID().slice(0, 8);
    const dir = `/tmp/bt-pathlinks-${token}`;
    const file = `docs/note-${token}.md`;

    await textarea(p).fill('/x sh');
    await textarea(p).press('Enter');
    await expect(xtermContainer(p)).toContainText('$', { timeout: 45_000 });
    await focusXterm(p);

    await p.keyboard.type(`mkdir -p ${dir}/start ${dir}/work/docs && echo '# found-${token}' > ${dir}/work/${file} && cd ${dir}/start && echo ready-${token}`);
    await p.keyboard.press('Enter');
    await expect(xtermContainer(p)).toContainText(`ready-${token}`, { timeout: 15_000 });

    // The child moves; the shell does not. Printed like Claude Code's status lines.
    await p.keyboard.type(`sh -c 'cd ../work && echo "Read ${file} (1 lines)" && exec sleep 300'`);
    await p.keyboard.press('Enter');
    await expect(xtermContainer(p)).toContainText(`Read ${file} (1 lines)`, { timeout: 15_000 });

    try {
      // Point at the path, move once more so xterm resolves the link under the pointer, click.
      let target: { x: number; y: number } | null = null;
      await expect.poll(async () => (target = await cellOf(p, file)) !== null,
        { timeout: 10_000, message: 'the path is not on screen' }).toBe(true);
      await p.mouse.move(target!.x + 4, target!.y);
      await p.mouse.move(target!.x + 8, target!.y);
      await p.mouse.click(target!.x + 8, target!.y);

      await expect(viewerLayer(p), 'the click opened no viewer').toBeVisible({ timeout: 15_000 });
      await expect(viewerLayer(p), 'the viewer opened the wrong file').toContainText(`found-${token}`, { timeout: 15_000 });
      await expect(viewerLayer(p).locator('.error-state')).toHaveCount(0);
    } finally {
      await p.keyboard.press('Escape').catch(() => {});
      await focusXterm(p).catch(() => {});
      await p.keyboard.press('Control+C').catch(() => {});
      await p.keyboard.type(`rm -rf ${dir}; exit`).catch(() => {});
      await p.keyboard.press('Enter').catch(() => {});
    }
  });
});
