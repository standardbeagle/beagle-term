// e2e: windows: local shell or ConPTY terminal
/**
 * Drag to scroll on the WINDOW's terminal with a touchscreen (a tablet): the same gesture layer as the phone
 * (src/lib/utils/touch-scroll.ts), wired in pty-setup.ts to hand xterm one wheel event per notch.
 *
 * xterm's own touch handling scrolls only its viewport, and the alternate screen has none — so before this, a
 * finger over a full-screen Claude Code did nothing. Each case runs mock-scroll-tui.js inline and swipes over the
 * terminal with real touches (CDP touch emulation, on before the page loads so xterm sees a touch device):
 *
 *  - alt screen + SGR mouse: xterm sends wheel reports
 *  - alt screen, no mouse: xterm sends arrows (its alternate scroll)
 *  - normal buffer: xterm's own touch scrolling moves the scrollback viewport, and the program gets nothing
 */

import { test, expect, type Page } from '@playwright/test';
import { mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';
const MOCK = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

function writeLauncher(token: string, mode: string): string {
  const dir = mkdtempSync(join(e2eTmpdir(), `beagle-touch-scroll-${token}-`));
  if (isWindows) {
    const path = join(dir, 'scrolltui.cmd');
    writeFileSync(path, `@node "${MOCK}" ${token} ${mode}\r\n`);
    return path;
  }
  const path = join(dir, 'scrolltui');
  writeFileSync(path, `#!/bin/sh\nexec node '${MOCK}' ${token} ${mode}\n`);
  chmodSync(path, 0o755);
  return path;
}

/** The terminal running `token`: its text, its viewport line, and its box. */
async function terminalOf(page: Page, token: string) {
  return page.evaluate(({ tok, active }) => {
    const all = Array.from(document.querySelectorAll(`${active} .xterm`)) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; viewportY: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const term = el.__beagleXterm;
      if (!term) continue;
      let text = '';
      for (let i = 0; i < term.buffer.active.length; i++) text += (term.buffer.active.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (!text.includes(`agent-${tok}`)) continue;
      const r = el.getBoundingClientRect();
      return { text, viewportY: term.buffer.active.viewportY, box: { x: r.x, y: r.y, width: r.width, height: r.height } };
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

async function start(page: Page, mode: string) {
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 5 });
  const token = randomUUID().slice(0, 8);
  await closeAllSessions();
  await waitForSession(page, '/?auto-session');
  await runCommand(page, `/x ${writeLauncher(token, mode).replace(/\\/g, '/')}`);
  await expect.poll(async () => (await terminalOf(page, token))?.text ?? '', { timeout: 30_000 }).toContain('SCROLL wheelUp=0');
  return token;
}

test.describe('touchscreen drag on the window’s terminal', () => {
  test.setTimeout(120_000);
  test.afterEach(async () => {
    await closeAllSessions();
  });

  test('over a full-screen program with SGR mouse reporting, a swipe is wheel reports', async ({ page }) => {
    const token = await start(page, 'mouse');
    const t = (await terminalOf(page, token))!;
    const x = t.box.x + t.box.width / 2;
    const y = t.box.y + Math.min(t.box.height / 2, 200);
    await swipe(page, x, y - 60, y + 90);
    await expect.poll(async () => scrollCounts((await terminalOf(page, token))!.text)?.wheelUp ?? 0, { timeout: 10_000 }).toBeGreaterThanOrEqual(3);
    await swipe(page, x, y + 90, y - 60);
    await expect.poll(async () => scrollCounts((await terminalOf(page, token))!.text)?.wheelDown ?? 0, { timeout: 10_000 }).toBeGreaterThanOrEqual(3);
    const n = scrollCounts((await terminalOf(page, token))!.text)!;
    expect(n.arrowUp + n.arrowDown).toBe(0);
  });

  test('over a full-screen program without mouse reporting, a swipe is arrows', async ({ page }) => {
    const token = await start(page, 'nomouse');
    const t = (await terminalOf(page, token))!;
    const x = t.box.x + t.box.width / 2;
    const y = t.box.y + Math.min(t.box.height / 2, 200);
    await swipe(page, x, y + 90, y - 60);
    await expect.poll(async () => scrollCounts((await terminalOf(page, token))!.text)?.arrowDown ?? 0, { timeout: 10_000 }).toBeGreaterThanOrEqual(3);
    const n = scrollCounts((await terminalOf(page, token))!.text)!;
    expect(n.wheelUp + n.wheelDown).toBe(0);
  });

  test('in the normal buffer a swipe scrolls the scrollback and sends the program nothing', async ({ page }) => {
    const token = await start(page, 'scroll');
    const t = (await terminalOf(page, token))!;
    const x = t.box.x + t.box.width / 2;
    const y = t.box.y + t.box.height / 2;
    const before = t.viewportY;
    await swipe(page, x, y - 80, y + 80);
    await expect.poll(async () => (await terminalOf(page, token))!.viewportY, { timeout: 10_000 }).toBeLessThan(before);
    await page.waitForTimeout(500);
    const n = scrollCounts((await terminalOf(page, token))!.text)!;
    expect(n.wheelUp + n.wheelDown + n.arrowUp + n.arrowDown + n.other).toBe(0);
  });
});
