// e2e: linux
/**
 * A terminal the user just started is built once. Its process id and directory are written on the block's record when
 * the spawn is answered, and that write used to destroy the terminal on screen and build another in its place, a
 * fraction of a second after it opened (output-groups.ts, docs/states/terminal-built-once.md).
 */
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, textarea } from '../fixtures';

/** Counts every terminal element the page ever draws, from now on: one replaced between two looks still counts. */
async function countBuilds(page: Page) {
  await page.evaluate(() => {
    const w = window as unknown as { __terminalsBuilt: Set<Element> };
    w.__terminalsBuilt = new Set(document.querySelectorAll('.inline-pty .xterm'));
    const look = (node: Node) => {
      if (!(node instanceof Element)) return;
      const found = [...(node.matches('.xterm') ? [node] : []), ...node.querySelectorAll('.xterm')];
      for (const el of found) if (el.closest('.inline-pty')) w.__terminalsBuilt.add(el);
    };
    new MutationObserver((changes) => changes.forEach((c) => c.addedNodes.forEach(look)))
      .observe(document.body, { childList: true, subtree: true });
  });
}

const built = (page: Page) =>
  page.evaluate(() => (window as unknown as { __terminalsBuilt: Set<Element> }).__terminalsBuilt.size);

/** What the one terminal on screen shows. */
const shown = (page: Page) => page.evaluate(() => {
  const el = document.querySelector('.inline-pty .xterm') as unknown as {
    __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim: boolean): string } | undefined } } };
  } | null;
  const buffer = el?.__beagleXterm?.buffer.active;
  if (!buffer) return '';
  return Array.from({ length: buffer.length }, (_, i) => buffer.getLine(i)?.translateToString(true) ?? '').join('\n');
});

test.describe('a new terminal is built once', () => {
  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
    await countBuilds(page);
  });

  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  for (const [what, verb] of [['a tile', '/tile'], ['a terminal in the console', '/x']] as const) {
    test(what, async ({ page }) => {
      await textarea(page).fill(`${verb} pwsh -NoLogo -NoProfile -NoExit -Command "Write-Host program-started"`);
      await textarea(page).press('Enter');
      await expect.poll(() => shown(page), { timeout: 20_000 }).toContain('program-started');

      // Typed and answered: the process is bound to this block, so its id and directory have been written on the record.
      await page.keyboard.type('"typed-" + (40 + 2)');
      await page.keyboard.press('Enter');
      await expect.poll(() => shown(page), { timeout: 10_000 }).toContain('typed-42');

      expect(await built(page), 'terminals drawn for one started terminal').toBe(1);
    });
  }
});
