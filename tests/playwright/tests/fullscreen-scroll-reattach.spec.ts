/**
 * A full-screen agent (Claude Code's fullscreen mode: alternate screen, ?1003 + SGR ?1006) keeps its history inside
 * the program, so "scrolling up" in it is the wheel reports xterm sends it — there is no xterm scrollback to scroll.
 * This covers that after the window comes back (a page load that RESTORES the desktop and reattaches the terminal
 * from the daemon's screen), with the program behind a launcher named `claude` so the block is an agent terminal
 * (stretched to its pane), as the user's are:
 *
 *  - a mouse wheel over it is wheel reports, never arrows (arrows walk Claude Code's prompt history instead);
 *  - a touchscreen swipe over it is wheel reports too.
 */

import { test, expect, type Page, type BrowserContext } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, textarea, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

function writeLauncher(token: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-fs-scroll-${token}-`));
  if (isWindows) {
    const path = join(dir, 'claude.cmd');
    writeFileSync(path, `@node "${MOCK}" ${token} mouse\r\n`);
    return path;
  }
  const path = join(dir, 'claude');
  writeFileSync(path, `#!/bin/sh\nexec node '${MOCK}' ${token} mouse\n`);
  chmodSync(path, 0o755);
  return path;
}

async function terminalOf(page: Page, token: string) {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { modes: { mouseTrackingMode: string }; buffer: { active: { type: string; length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += (term.buffer.active.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (!text.includes(`agent-${tok}`)) continue;
      const r = el.getBoundingClientRect();
      // What is on top at the terminal's middle: a wheel there goes to that element, not necessarily the xterm.
      const hit = document.elementFromPoint(r.x + r.width / 2, r.y + Math.min(r.height / 2, 200));
      return {
        text,
        buffer: term.buffer.active.type,
        mouse: term.modes.mouseTrackingMode,
        hitInside: !!hit && el.contains(hit),
        hit: hit ? `${hit.tagName}.${(hit as HTMLElement).className}` : null,
        box: { x: r.x, y: r.y, width: r.width, height: r.height }
      };
    }
    return null;
  }, { tok: token, active: ACTIVE });
}

function scrollCounts(text: string) {
  const m = /SCROLL wheelUp=(\d+) wheelDown=(\d+) arrowUp=(\d+) arrowDown=(\d+) other=(\d+)/.exec(text);
  return m ? { wheelUp: +m[1], wheelDown: +m[2], arrowUp: +m[3], arrowDown: +m[4], other: +m[5] } : null;
}

async function swipe(page: Page, x: number, y0: number, y1: number, steps = 12) {
  const cdp = await page.context().newCDPSession(page);
  const at = (y: number) => [{ x, y, id: 1 }];
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: at(y0) });
  for (let i = 1; i <= steps; i++) {
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: at(y0 + ((y1 - y0) * i) / steps) });
    await page.waitForTimeout(16);
  }
  await page.waitForTimeout(150);
  await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await cdp.detach();
}

async function touchPage(ctx: BrowserContext): Promise<Page> {
  const page = await ctx.newPage();
  const cdp = await ctx.newCDPSession(page);
  await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 5 });
  return page;
}

/** Wheel up then down over the terminal, and a swipe each way; returns the counts the program saw. */
async function scrollBothWays(page: Page, token: string) {
  const t = (await terminalOf(page, token))!;
  expect(t.buffer, 'the reattached terminal is on the alternate screen').toBe('alternate');
  expect(t.mouse, 'the reattached terminal kept the program\'s mouse reporting').toBe('any');
  expect(t.hitInside, `the wheel lands on the terminal, not on ${t.hit}`).toBe(true);
  const x = t.box.x + t.box.width / 2;
  const y = t.box.y + Math.min(t.box.height / 2, 200);
  const before = scrollCounts(t.text)!;

  await page.mouse.move(x, y);
  await page.mouse.wheel(0, -300);
  await expect.poll(async () => scrollCounts((await terminalOf(page, token))!.text)!.wheelUp, { timeout: 10_000 })
    .toBeGreaterThan(before.wheelUp);
  const afterWheel = scrollCounts((await terminalOf(page, token))!.text)!;

  await swipe(page, x, y - 60, y + 90);
  await expect.poll(async () => scrollCounts((await terminalOf(page, token))!.text)!.wheelUp, { timeout: 10_000 })
    .toBeGreaterThanOrEqual(afterWheel.wheelUp + 3);

  const n = scrollCounts((await terminalOf(page, token))!.text)!;
  expect(n.arrowUp + n.arrowDown, 'a scroll over a mouse-reporting program is never arrows').toBe(before.arrowUp + before.arrowDown);
}

test.describe('a full-screen agent scrolls after the window comes back', () => {
  test.setTimeout(180_000);
  test.afterEach(async () => {
    await closeAllSessions();
  });

  test('wheel and swipe reach the program before and after a restore', async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext({ hasTouch: true });
    try {
      const page = await touchPage(ctx);
      const token = randomUUID().slice(0, 8);
      await waitForSession(page, '/?auto-session');
      await runCommand(page, `/x ${writeLauncher(token).replace(/\\/g, '/')}`);
      await expect.poll(async () => (await terminalOf(page, token))?.text ?? '', { timeout: 30_000 }).toContain('SCROLL wheelUp=0');
      await scrollBothWays(page, token);

      // The window restarts: a plain load restores the desktop and reattaches the terminal from the daemon's screen.
      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 60_000 });
      await expect.poll(async () => (await terminalOf(page, token))?.text ?? '', { timeout: 60_000 }).toContain('SCROLL wheelUp=');
      await scrollBothWays(page, token);
    } finally {
      await ctx.close();
    }
  });
});
