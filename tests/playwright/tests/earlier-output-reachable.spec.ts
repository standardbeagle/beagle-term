/**
 * What a pane printed before a terminal started stays reachable, whatever terminal is below it.
 *
 * Reported as "cli output was pushed off screen and was un viewable by an xterm in the output stream": an agent's
 * terminal was drawn over its whole pane with the pane's scrolling off, so every earlier command's output was under
 * it with no way to scroll there. Each case prints many lines, starts a terminal below them, and then reads an
 * earlier line the way a user does: it must be inside the pane AND the topmost thing at its place, not merely in
 * the page.
 *
 * The programs are fakes: a script named `claude` is an agent to the daemon (agent-detail.spec.ts), any other name is
 * an ordinary terminal. Screenshots go to `test-results/earlier-output-shots/` at the repository root.
 */

import { test, expect, type Locator, type Page } from '@playwright/test';
import { chmodSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, isWindows, runCommand, textarea, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const SHOTS = resolve(__dirname, '../../../test-results/earlier-output-shots');
const SCROLL_TUI = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

const scroller = (page: Page) => page.locator(`${active} .output-container`);
const blockOf = (page: Page, command: string) =>
  page.locator(`${active} .exec-slot:not(.parked) .execution-block`).filter({ has: page.locator('.xterm') })
    .filter({ has: page.locator('[data-block-header]', { hasText: command }) }).last();
const agentBlock = (page: Page) => page.locator(`${active} .exec-slot:not(.parked) .execution-block.stretched`);

/** A program named `name`: prints `lines` numbered lines, `everyMs` apart, then stays running. */
function writeProgram(name: string, lines: number, everyMs: number): string {
  const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-'));
  const js = join(dir, `${name}.js`);
  writeFileSync(js, `let i = 0; const t = setInterval(() => { if (++i > ${lines}) { clearInterval(t); return; }
    process.stdout.write('${name}-row-' + i + '\\r\\n'); }, ${everyMs}); setInterval(() => {}, 60000);\n`);
  return launcher(dir, name, `"${js}"`);
}

function launcher(dir: string, name: string, args: string): string {
  const path = join(dir, isWindows ? `${name}.cmd` : name);
  writeFileSync(path, isWindows ? `@node ${args}\r\n` : `#!/bin/sh\nexec node ${args}\n`);
  if (!isWindows) chmodSync(path, 0o755);
  return path.replace(/\\/g, '/');
}

/** Whether `text` (a whole printed line) is inside its scroller and nothing is drawn over it. */
function seen(page: Page, text: string): Promise<boolean> {
  return page.evaluate(({ sel, text }) => {
    for (const root of document.querySelectorAll(`${sel} .output-container`)) {
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      for (let n = walker.nextNode(); n; n = walker.nextNode()) {
        const m = new RegExp(`(^|\\s)${text}(\\s|$)`).exec(n.nodeValue ?? '');
        if (!m) continue;
        const range = document.createRange();
        const at = m.index + m[1].length;
        range.setStart(n, at);
        range.setEnd(n, at + text.length);
        const r = range.getBoundingClientRect();
        const box = (n.parentElement!.closest('.pane, .output-container') as HTMLElement).getBoundingClientRect();
        if (r.height === 0 || r.top < box.top || r.bottom > box.bottom) continue;
        const top = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
        if (top && (n.parentElement!.contains(top) || top.contains(n))) return true;
      }
    }
    return false;
  }, { sel: active, text });
}

const size = (block: Locator) => block.locator('.xterm').first().evaluate((el) => {
  const t = (el as HTMLElement & { __beagleXterm?: { cols: number; rows: number } }).__beagleXterm;
  return `${t?.cols}x${t?.rows}`;
});

/** How far `block` is from filling its scroller exactly: 0 when it is the whole view. */
const offView = (block: Locator) => block.evaluate((el) => {
  const b = el.getBoundingClientRect();
  const s = el.closest('.pane, .output-container')!.getBoundingClientRect();
  return Math.max(Math.abs(b.top - s.top), Math.abs(b.bottom - s.bottom));
});

/** Px of `block` below the bottom edge of its scroller (cut off). */
const cutOff = (block: Locator) => block.evaluate((el) =>
  Math.round(el.getBoundingClientRect().bottom - el.closest('.pane, .output-container')!.getBoundingClientRect().bottom));

async function wheelOver(page: Page, target: Locator, deltaY: number, times = 1) {
  const b = (await target.boundingBox())!;
  await page.mouse.move(b.x + Math.min(60, b.width / 2), b.y + Math.min(10, b.height / 2));
  for (let i = 0; i < times; i++) await page.mouse.wheel(0, deltaY);
}

async function shoot(page: Page, name: string) {
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: join(SHOTS, `${name}.png`) });
}

async function open(page: Page, height = 820) {
  await closeAllSessions();
  await page.setViewportSize({ width: 1400, height });
  await waitForSession(page, '/?auto-session');
}

const print = (page: Page, word: string, n: number) => runCommand(page, `1..${n} | ForEach-Object { "${word}-$_" }`);

test.describe('output above a terminal stays reachable', () => {
  test.setTimeout(150_000);
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('an agent terminal fills the pane, and the output above it scrolls into view', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await expect.poll(() => seen(page, 'early-200')).toBe(true);
    await runCommand(page, `/x ${writeProgram('claude', 5, 20)}`);
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
    await page.waitForTimeout(1000);
    await shoot(page, 'agent-open');
    await expect.poll(() => offView(agentBlock(page)), { message: 'the agent is not the whole view' }).toBeLessThanOrEqual(2);
    const before = await size(agentBlock(page));

    await wheelOver(page, agentBlock(page).locator('[data-block-header]'), -300);
    await page.waitForTimeout(500);
    await shoot(page, 'agent-scrolled-up');
    expect(await seen(page, 'early-200'), 'the output above the agent cannot be scrolled to').toBe(true);
    await wheelOver(page, scroller(page), -20_000);
    await expect.poll(() => seen(page, 'early-1'), { message: 'the first line cannot be reached' }).toBe(true);
    // Out of view, the agent has a stub on the live shelf, which takes height from the pane. Longer than the
    // terminal's own resize delay: the program must not have been resized by it.
    const stub = page.locator(`${active} [data-testid="live-shelf-stub"]`);
    await expect(stub).toHaveCount(1);
    await page.waitForTimeout(600);
    expect(await size(agentBlock(page)), 'scrolling resized the terminal').toBe(before);
    await shoot(page, 'agent-scrolled-to-top');

    await stub.click();
    await expect.poll(() => offView(agentBlock(page)), { message: 'the shelf did not bring the agent back' }).toBeLessThanOrEqual(2);
    await page.waitForTimeout(600);
    expect(await size(agentBlock(page))).toBe(before);

    // The button: no scroll over the terminal needed, and the keyboard carries on from there.
    await agentBlock(page).getByTestId('earlier-output').click();
    await expect.poll(() => seen(page, 'early-200'), { message: '"Earlier output" did not show it' }).toBe(true);
    await shoot(page, 'agent-earlier-output');
    const top = await scroller(page).evaluate((el) => el.scrollTop);
    await page.keyboard.press('PageUp');
    await expect.poll(() => scroller(page).evaluate((el) => el.scrollTop), { message: 'PageUp does not scroll the pane' }).toBeLessThan(top - 100);

    // The keyboard alone, from inside the terminal: out of it, into the history, up.
    await wheelOver(page, scroller(page), 20_000);
    await expect.poll(() => offView(agentBlock(page))).toBeLessThanOrEqual(2);
    await agentBlock(page).locator('.xterm').first().click();
    await page.keyboard.press('Control+Shift+Tab');
    await page.keyboard.press('Alt+ArrowUp');
    await page.keyboard.press('ArrowUp');
    await expect.poll(() => seen(page, 'early-1'), { message: 'the keyboard cannot reach the output above' }).toBe(true);
    await page.waitForTimeout(600);
    expect(await size(agentBlock(page))).toBe(before);
  });

  test('with a finger: "Earlier output", then a swipe', async ({ page }) => {
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 5 });
    const touch = (type: string, x?: number, y?: number) =>
      cdp.send('Input.dispatchTouchEvent', { type: type as 'touchStart', touchPoints: x === undefined ? [] : [{ x, y: y!, id: 1 }] });
    await open(page);
    await print(page, 'early', 200);
    await runCommand(page, `/x ${writeProgram('claude', 5, 20)}`);
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
    await expect.poll(() => offView(agentBlock(page))).toBeLessThanOrEqual(2);
    const b = (await agentBlock(page).getByTestId('earlier-output').boundingBox())!;
    await touch('touchStart', b.x + b.width / 2, b.y + b.height / 2);
    await touch('touchEnd');
    await expect.poll(() => seen(page, 'early-200')).toBe(true);
    const top = await scroller(page).evaluate((el) => el.scrollTop);
    const v = (await scroller(page).boundingBox())!;
    await touch('touchStart', v.x + 200, v.y + 100);
    for (let i = 1; i <= 12; i++) { await touch('touchMove', v.x + 200, v.y + 100 + i * 25); await page.waitForTimeout(16); }
    await touch('touchEnd');
    await expect.poll(() => scroller(page).evaluate((el) => el.scrollTop), { message: 'a swipe does not scroll the pane' }).toBeLessThan(top - 100);
  });

  test('an ordinary inline terminal stays in view as it grows, and the output above it scrolls into view', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await runCommand(page, `/x ${writeProgram('builder', 24, 100)}`);
    const block = blockOf(page, 'builder');
    await expect.poll(() => block.evaluate((el) => el.getBoundingClientRect().height), { timeout: 30_000 }).toBeGreaterThan(300);
    await page.waitForTimeout(1500);
    await shoot(page, 'inline-grown');
    const cut = await cutOff(block);
    const before = await size(block);

    await wheelOver(page, scroller(page), -300);
    await page.waitForTimeout(500);
    await shoot(page, 'inline-scrolled-up');
    expect.soft(await seen(page, 'early-200'), 'the output above the terminal cannot be scrolled to').toBe(true);
    await wheelOver(page, scroller(page), -20_000);
    await expect.poll(() => seen(page, 'early-1')).toBe(true);
    expect(await size(block)).toBe(before);
    expect(cut, 'the terminal grew under the bottom edge of the pane').toBeLessThanOrEqual(1);
  });

  test('a full-screen program taller than the pane does not trap the view', async ({ page }) => {
    await open(page, 520);
    await print(page, 'early', 200);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-'));
    await runCommand(page, `/x ${launcher(dir, 'monitor', `"${SCROLL_TUI}" ${randomUUID().slice(0, 8)} mouse`)}`);
    const block = blockOf(page, 'monitor');
    await expect.poll(() => block.evaluate((el) => el.getBoundingClientRect().height), { timeout: 30_000 }).toBeGreaterThan(400);
    await page.waitForTimeout(1500);
    await shoot(page, 'fullscreen-covering');
    expect(await cutOff(block), 'the program is cut off by the bottom of the pane').toBeLessThanOrEqual(1);
    const before = await size(block);
    // The wheel over it is the program's, and its header is above the fold.
    await page.locator(`${active} [data-testid="earlier-output"]`).click();
    await expect.poll(() => seen(page, 'early-200'), { message: 'the output above the program cannot be reached' }).toBe(true);
    await shoot(page, 'fullscreen-earlier-output');
    await expect(page.locator(`${active} [data-testid="earlier-output"]`)).toHaveCount(0);
    expect(await size(block)).toBe(before);
  });

  test('with several terminals running, the first one is still a scroll away', async ({ page }) => {
    await open(page);
    await print(page, 'early', 60);
    for (const name of ['first', 'second', 'third']) await runCommand(page, `/x ${writeProgram(name, 24, 20)}`);
    const third = blockOf(page, 'third');
    await expect.poll(() => third.evaluate((el) => el.getBoundingClientRect().height), { timeout: 30_000 }).toBeGreaterThan(300);
    await page.waitForTimeout(1000);
    expect(await cutOff(third)).toBeLessThanOrEqual(1);
    const before = await size(third);
    await scroller(page).hover({ position: { x: 4, y: 4 } });
    await page.mouse.wheel(0, -20_000);
    await expect.poll(() => seen(page, 'early-1')).toBe(true);
    await page.waitForTimeout(600);
    expect(await size(third)).toBe(before);
  });

  // ---- A new command follows its output ("I ran a new command and scrolling wasn't turned back on") ----

  /** Scrolls the pane's history up with the wheel, away from the end. */
  async function scrollUp(page: Page, pane = scroller(page)) {
    await wheelOver(page, pane, -1500);
    await expect.poll(() => pane.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)).toBeGreaterThan(500);
  }
  const slowly = (word: string, n: number) => `1..${n} | ForEach-Object { "${word}-$_"; Start-Sleep -Milliseconds 30 }`;

  test('scrolled up, a new command with long output is followed to its end; scrolling up again is kept', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await scrollUp(page);
    await runCommand(page, slowly('late', 100));
    await expect.poll(() => seen(page, 'late-100'), { timeout: 30_000, message: 'the new output ran on out of view' }).toBe(true);

    await runCommand(page, slowly('more', 150));
    await expect(scroller(page)).toContainText('more-40', { timeout: 30_000 });
    await scrollUp(page);
    const top = await scroller(page).evaluate((el) => el.scrollTop);
    await expect(scroller(page)).toContainText('more-150', { timeout: 30_000 });
    expect(await scroller(page).evaluate((el) => el.scrollTop), 'output pulled the view back down').toBe(top);
  });

  test('scrolled up, a new inline terminal is followed as it grows', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await scrollUp(page);
    await runCommand(page, `/x ${writeProgram('builder', 24, 100)}`);
    const block = blockOf(page, 'builder');
    await expect.poll(() => block.evaluate((el) => el.getBoundingClientRect().height), { timeout: 30_000 }).toBeGreaterThan(300);
    await page.waitForTimeout(1500);
    await shoot(page, 'follow-inline');
    expect(await cutOff(block), 'the terminal grew under the bottom edge of the pane').toBeLessThanOrEqual(1);
  });

  test('scrolled up with the history at its cap, a new command is followed', async ({ page }) => {
    await open(page);
    await page.evaluate(async () => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as
        { desktopStore: { addSystemError(command: string, message: string): void } };
      // A message's block is named by its millisecond.
      for (let i = 0; i < 520; i++) {
        desktopStore.addSystemError(`fill ${i}`, `filler ${i}`);
        await new Promise((done) => setTimeout(done, 2));
      }
    });
    await expect(page.locator(`${active} .execution-block`)).toHaveCount(500, { timeout: 30_000 });
    await scrollUp(page);
    await textarea(page).fill(slowly('late', 60));
    await textarea(page).press('Enter');
    await expect(scroller(page)).toContainText('late-60', { timeout: 30_000 });
    await page.waitForTimeout(500);
    await shoot(page, 'follow-at-cap');
    expect(await seen(page, 'late-60'), 'the new output ran on out of view').toBe(true);
  });

  test('a command run after an agent shows its output, and the pane still scrolls', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await runCommand(page, `/x ${writeProgram('claude', 5, 20)}`);
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
    await page.waitForTimeout(1000);
    const before = await size(agentBlock(page));
    await runCommand(page, slowly('late', 60));
    await expect(scroller(page)).toContainText('late-60', { timeout: 30_000 });
    await page.waitForTimeout(500);
    await shoot(page, 'after-agent');
    expect(await seen(page, 'late-60'), 'the output is hidden by the agent terminal').toBe(true);
    await wheelOver(page, scroller(page), -20_000);
    await expect.poll(() => seen(page, 'early-1')).toBe(true);
    expect(await size(agentBlock(page))).toBe(before);
  });

  test('in split panes, only the pane a command runs in goes back to its end', async ({ page }) => {
    await open(page);
    await page.setViewportSize({ width: 1900, height: 820 });
    await print(page, 'left', 200);
    await page.keyboard.press('Shift+Alt+N');
    const auto = page.locator('.autocomplete-input');
    await expect(auto).toBeVisible({ timeout: 5_000 });
    await auto.fill('local');
    await auto.press('Enter');
    await expect(page.locator(`${active} .execution-block`)).toHaveCount(0, { timeout: 30_000 });
    await print(page, 'right', 200);
    await page.keyboard.press('Control+Alt+s');
    const [left, right] = [page.getByTestId('pane-main'), page.getByTestId('pane-split')];
    // An idle pane is drawn as a strip: drag the border so both stay live.
    const border = (await page.getByTestId('split-handle').boundingBox())!;
    const area = (await page.getByTestId('split-panes').boundingBox())!;
    await page.mouse.move(border.x + border.width / 2, border.y + border.height / 2);
    await page.mouse.down();
    await page.mouse.move(area.x + area.width / 2, border.y + border.height / 2, { steps: 8 });
    await page.mouse.up();
    await expect(left).toBeVisible({ timeout: 5_000 });
    await page.waitForTimeout(800);
    await scrollUp(page, right);
    await scrollUp(page, left);
    const leftTop = await left.evaluate((el) => el.scrollTop);
    await runCommand(page, slowly('late', 60)); // the right pane is the foreground
    await expect(right).toContainText('late-60', { timeout: 30_000 });
    await page.waitForTimeout(500);
    await shoot(page, 'follow-split');
    expect(await seen(page, 'late-60'), 'the new output ran on out of view').toBe(true);
    expect(await left.evaluate((el) => el.scrollTop), 'the other pane was moved').toBe(leftTop);

    // An agent in a pane: the output above it is reachable there too.
    await runCommand(page, `/x ${writeProgram('claude', 5, 20)}`);
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
    await expect.poll(() => offView(agentBlock(page))).toBeLessThanOrEqual(2);
    await wheelOver(page, agentBlock(page).locator('[data-block-header]'), -300);
    await expect.poll(() => seen(page, 'late-60'), { message: 'the output above the agent cannot be scrolled to' }).toBe(true);
  });
});
