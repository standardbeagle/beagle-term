// e2e: linux and windows: starts a .cmd program there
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
import { closeAllSessions, isWindows, runCommand, textarea, waitForSession, addTerminalBeside } from '../fixtures';
import { blockProblems, DOCK_COLUMNS, expectBlocksReachable } from '../fixtures/blocks';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const SHOTS = resolve(__dirname, '../../../test-results/earlier-output-shots');
const SCROLL_TUI = resolve(__dirname, '../fixtures/mock-scroll-tui.js');

const scroller = (page: Page) => page.locator(`${active} .output-container`);
// By the command it runs: an inline terminal is an inset card whose header title is a template (project first, #450),
// so the header's text no longer names the command.
const blockOf = (page: Page, command: string) =>
  page.locator(`${active} .exec-slot:not(.parked) .execution-block[data-command*="${command}"]`).filter({ has: page.locator('.xterm') }).last();
const agentBlock = (page: Page, within: Locator = page.locator(active)) => within.locator('.exec-slot:not(.parked) .execution-block.stretched');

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
/**
 * The console's list folds finished output away (docs/features/cli.md, Decision 2): a finished row collapses once a
 * newer command starts, and the oldest go under "N earlier commands". The reader opens the fold (print() keeps its
 * own block open) and then scrolls.
 */
async function openRows(page: Page): Promise<void> {
  await page.evaluate((sel) => {
    for (const fold of document.querySelectorAll<HTMLElement>(`${sel} [data-testid="earlier-fold"]`)) fold.click();
  }, active);
}

async function seen(page: Page, text: string): Promise<boolean> {
  await openRows(page);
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

/**
 * Starts a terminal at the prompt and waits until it has the keyboard: what is typed before that is
 * typed ahead into the program (center-focus), so a next command typed at once would go to it.
 */
async function start(page: Page, path: string, within: Locator = page.locator(active)) {
  await runCommand(page, `/x ${path}`);
  const newest = within.locator('.exec-slot:not(.parked) .execution-block').last();
  await expect(newest.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 30_000 });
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

/**
 * Prints n lines as one command, and keeps its block open: the console's list collapses a finished row once a newer
 * command starts (docs/features/cli.md, Decision 2), unless the reader opened it. These cases are about reaching
 * output by scrolling, so the reader opens it — the toggle twice: closed, then open by choice.
 */
async function print(page: Page, word: string, n: number): Promise<void> {
  await runCommand(page, `1..${n} | ForEach-Object { "${word}-$_" }`);
  const printed = page.locator(`${active} .execution-block`).filter({ hasText: `${word}-${n}` }).last();
  await expect(printed).toContainText(`${word}-${n}`, { timeout: 30_000 });
  // By its id: collapsed by hand, the block's output is unmounted and its text no longer finds it.
  const id = await printed.getAttribute('data-execution-id');
  const toggle = page.locator(`${active} .execution-block[data-execution-id="${id}"] .collapse-toggle`).first();
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
}

test.describe('output above a terminal stays reachable', () => {
  test.setTimeout(150_000);
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('an agent terminal fills the pane, and the output above it scrolls into view', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await expect.poll(() => seen(page, 'early-200')).toBe(true);
    await start(page, writeProgram('claude', 5, 20));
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
    // The agent has a row in the console's live list (docs/features/cli.md; the console header's count opens it).
    // Longer than the terminal's own resize delay: scrolling must not have resized the program.
    await page.locator(`${active} [data-testid="console-header-count"]`).click();
    const go = page.locator(`${active} [data-testid="live-list"] [data-testid="live-go"]`).first();
    await expect(go).toHaveCount(1);
    await page.waitForTimeout(600);
    expect(await size(agentBlock(page)), 'scrolling resized the terminal').toBe(before);
    await shoot(page, 'agent-scrolled-to-top');

    await go.click();
    await expect.poll(() => offView(agentBlock(page)), { message: 'the live list did not bring the agent back' }).toBeLessThanOrEqual(2);
    await page.waitForTimeout(600);
    expect(await size(agentBlock(page))).toBe(before);

    // The button: no scroll over the terminal needed, and the keyboard carries on from there.
    await agentBlock(page).getByTestId('earlier-output').click();
    await expect.poll(() => seen(page, 'early-200'), { message: '"Earlier output" did not show it' }).toBe(true);
    await shoot(page, 'agent-earlier-output');
    const top = await scroller(page).evaluate((el) => el.scrollTop);
    await page.keyboard.press('PageUp');
    await expect.poll(() => scroller(page).evaluate((el) => el.scrollTop), { message: 'PageUp does not scroll the pane' }).toBeLessThan(top - 100);

    // PageUp scrolls smoothly: the poll above returns as soon as it has moved, while the browser is still animating it.
    // A wheel sent then is lost to the animation, which ends ~190 px further up. (Main passed only because its live
    // shelf, losing the agent's stub as the wheel brought it into view, re-pinned the pane to the end.) Wait for it to
    // settle, as a person between two gestures does, then wheel back down.
    let last = -1;
    await expect.poll(async () => {
      const now = await scroller(page).evaluate((el) => el.scrollTop);
      const settled = now === last;
      last = now;
      return settled;
    }, { intervals: [100, 100, 150, 200, 250] }).toBe(true);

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
    await start(page, writeProgram('claude', 5, 20));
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
    await start(page, writeProgram('builder', 24, 100));
    const block = blockOf(page, 'builder');
    await expect.poll(() => block.evaluate((el) => el.getBoundingClientRect().height), { timeout: 30_000 }).toBeGreaterThan(300);
    await page.waitForTimeout(1500);
    await shoot(page, 'inline-grown');
    const cut = await cutOff(block);
    const before = await size(block);

    // Over the card's own header: the terminal under it takes the wheel for its program (the inset card, #449).
    await wheelOver(page, block.locator('[data-block-header]'), -300);
    await page.waitForTimeout(500);
    await shoot(page, 'inline-scrolled-up');
    expect.soft(await seen(page, 'early-200'), 'the output above the terminal cannot be scrolled to').toBe(true);
    await wheelOver(page, scroller(page), -20_000);
    await expect.poll(() => seen(page, 'early-1')).toBe(true);
    expect(await size(block)).toBe(before);
    expect(cut, 'the terminal grew under the bottom edge of the pane').toBeLessThanOrEqual(1);
  });

  /** Docks the terminal that has the keyboard, once its program drew `text`, and brings it back by its card. */
  async function dockAndBack(page: Page, block: Locator, text: string) {
    // It has the keyboard before its program runs, and there is nothing to dock until then.
    await expect.poll(() => block.locator('.xterm').first().evaluate((el, text) => {
      const b = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(trim: boolean): string } | undefined } } } }).__beagleXterm?.buffer.active;
      for (let i = 0; b && i < b.length; i++) if (b.getLine(i)?.translateToString(true).includes(text)) return true;
      return false;
    }, text), { timeout: 30_000, message: 'the program has not drawn its lines' }).toBe(true);
    await page.keyboard.press('Control+Shift+D');
    const card = page.locator('aside.dock-sidebar [data-testid="dock-card"]');
    await expect(card).toHaveCount(1, { timeout: 15_000 });
    await expect(card).toContainText(text, { timeout: 30_000 });
    await card.click();
    await expect(card).toHaveCount(0);
  }

  /** Drags the terminal's bottom edge down: its height is the user's, also past the pane. */
  async function dragTaller(page: Page, block: Locator) {
    const handle = (await block.locator('.pty-resize-handle').boundingBox())!;
    await page.mouse.move(handle.x + 40, handle.y + handle.height / 2);
    await page.mouse.down();
    await page.mouse.move(handle.x + 40, handle.y + 300, { steps: 5 });
    await page.mouse.up();
    await expect.poll(() => block.evaluate((el) => el.getBoundingClientRect().height)).toBeGreaterThan(520);
  }

  // The label was drawn on the terminal's own title bar once the top of the terminal had scrolled under it.
  async function expectLabelBelowTitleBar(page: Page, block: Locator, shot: string) {
    const label = block.locator('.earlier-fade-label');
    await expect(label).toBeVisible({ timeout: 30_000 });
    await page.waitForTimeout(1000);
    await shoot(page, shot);
    const at = await block.evaluate((el) => {
      const box = (q: string) => el.querySelector(q)!.getBoundingClientRect();
      const [bar, fade, words] = [box('[data-block-header]'), box('.earlier-fade'), box('.earlier-fade-label')];
      const hit = document.elementFromPoint(words.left + words.width / 2, words.top + words.height / 2);
      return { bar: bar.bottom, fade: fade.top, words: words.top, onTop: !!hit?.closest('.earlier-fade-label') };
    });
    expect(at.fade, 'the fade is drawn on the title bar').toBeGreaterThanOrEqual(at.bar - 0.5);
    expect(at.words, 'the words are drawn on the title bar').toBeGreaterThanOrEqual(at.bar - 0.5);
    expect(at.onTop, 'something is drawn over the words').toBe(true);
    await label.click();
    await expect.poll(() => seen(page, 'early-200'), { message: 'the words do not go to the earlier output' }).toBe(true);
  }

  test('an agent terminal brought back from the dock: "earlier output" is below its title bar', async ({ page }) => {
    await open(page, 520);
    await print(page, 'early', 200);
    await start(page, writeProgram('claude', 60, 10));
    await dockAndBack(page, blockOf(page, 'claude'), 'claude-row-60');
    await expectLabelBelowTitleBar(page, blockOf(page, 'claude'), 'label-below-title-bar-agent');
  });

  test('a terminal the user made taller than the pane: "earlier output" is below its title bar', async ({ page }) => {
    await open(page, 520);
    await print(page, 'early', 200);
    await start(page, writeProgram('builder', 60, 10));
    const block = blockOf(page, 'builder');
    await page.waitForTimeout(1500);
    await dragTaller(page, block);
    await wheelOver(page, block.locator('[data-block-header]'), 20_000);
    await expectLabelBelowTitleBar(page, block, 'label-below-title-bar-sized');
  });

  // The block had one height, whatever the pane's: in a shorter pane its top rows were under the title bar.
  for (const [name, back] of [['started in the console', false], ['brought back from the dock', true]] as const) {
    test(`a full-screen program ${name} shows its first row below its title bar`, async ({ page }) => {
      await open(page, 520);
      await print(page, 'early', 200);
      const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-'));
      const js = join(dir, 'pager.js');
      writeFileSync(js, `const draw = () => { let s = '\\x1b[H\\x1b[2J'; const n = process.stdout.rows;
        for (let i = 1; i <= n; i++) s += '\\x1b[' + i + ';1H' + (i === n ? 'pager-last-row' : 'pager-row-' + i); process.stdout.write(s); };
        process.stdout.write('\\x1b[?1049h'); draw(); process.stdout.on('resize', draw); setInterval(() => {}, 60000);\n`);
      await start(page, launcher(dir, 'pager', `"${js}"`));
      if (back) await dockAndBack(page, blockOf(page, 'pager'), 'pager-last-row');
      const block = blockOf(page, 'pager');
      await expect(block.locator('.xterm-screen')).toBeVisible({ timeout: 30_000 });
      await page.waitForTimeout(1500);
      const look = () => block.evaluate((el) => {
        const t = (el.querySelector('.xterm') as HTMLElement & { __beagleXterm: { rows: number; buffer: { active: { getLine(y: number): { translateToString(trim: boolean): string } } } } }).__beagleXterm;
        const bar = el.querySelector('[data-block-header]')!.getBoundingClientRect();
        const screen = el.querySelector('.xterm-screen')!.getBoundingClientRect();
        const view = el.closest('.pane, .output-container')!.getBoundingClientRect();
        const row = screen.height / t.rows;
        // Along the whole row: the words of a label would lie on its middle.
        const over = [4, screen.width / 4, screen.width / 2, screen.width * 3 / 4]
          .map((x) => document.elementFromPoint(screen.left + x, screen.top + row / 2)).filter((e) => !e?.closest('.xterm')).length;
        return { first: t.buffer.active.getLine(0).translateToString(true), last: t.buffer.active.getLine(t.rows - 1).translateToString(true),
          underBar: bar.bottom - screen.top, belowView: screen.bottom - view.bottom, over, faded: el.querySelectorAll('.earlier-fade').length, rows: t.rows };
      });
      await shoot(page, `first-row-${back ? 'back' : 'started'}`);
      const at = await look();
      expect(at).toMatchObject({ first: 'pager-row-1', last: 'pager-last-row', over: 0, faded: 0 });
      expect(at.underBar, 'the first row is under the title bar').toBeLessThanOrEqual(0.5);
      expect(at.belowView, 'the last row is under the bottom of the pane').toBeLessThanOrEqual(0.5);
      // A taller window gives the program its rows back, a shorter one takes them again.
      await page.setViewportSize({ width: 1400, height: 820 });
      await expect.poll(async () => (await look()).rows).toBeGreaterThan(at.rows + 3);
      await page.setViewportSize({ width: 1400, height: 520 });
      await expect.poll(look).toMatchObject({ rows: at.rows, first: 'pager-row-1', last: 'pager-last-row', over: 0 });
      // Nothing lies on the program's rows, and the title bar still goes to the output above.
      await block.getByTestId('earlier-output').click();
      await expect.poll(() => seen(page, 'early-200'), { message: 'the output above cannot be reached' }).toBe(true);
    });
  }

  test('a full-screen program taller than the pane does not trap the view', async ({ page }) => {
    await open(page, 520);
    await print(page, 'early', 200);
    const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-'));
    await start(page, launcher(dir, 'monitor', `"${SCROLL_TUI}" ${randomUUID().slice(0, 8)} mouse`));
    const block = blockOf(page, 'monitor');
    await expect(block.locator('.xterm-screen')).toBeVisible({ timeout: 30_000 });
    await page.waitForTimeout(1500);
    // By itself it is as tall as the pane: taller only when the user made it so.
    await dragTaller(page, block);
    await wheelOver(page, block.locator('[data-block-header]'), 20_000);
    await page.waitForTimeout(600);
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
    for (const name of ['first', 'second', 'third']) await start(page, writeProgram(name, 24, 20));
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

  // ---- Opening a finished block: the end stays the end, whenever it is opened ----

  const fromEnd = (page: Page) => scroller(page).evaluate((el) => Math.round(el.scrollHeight - el.clientHeight - el.scrollTop));
  const caret = (page: Page, word: string) => page.locator(`${active} .execution-block`)
    .filter({ hasText: `ForEach-Object { "${word}-` }).locator('.collapse-toggle').first();
  /** Long after a command ended: any grace period for its last rows is over. */
  const LONG_AFTER_MS = 2500;

  // The short block's caret is in view at the end; the long one's is reached by scrolling up, and folding it brings
  // everything into view, so the pane is at its end again.
  for (const [name, lines] of [['short', 10], ['longer than the pane', 200]] as const) {
    test(`a finished block (${name}) opened long after it ended leaves a pane that was at its end there`, async ({ page }) => {
      await open(page);
      if (lines < 100) await print(page, 'before', 200);
      await print(page, 'early', lines);
      await page.waitForTimeout(LONG_AFTER_MS);
      await wheelOver(page, scroller(page), 20_000);
      await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
      const toggle = caret(page, 'early');
      if (lines < 100) await expect(toggle, 'the reader need not scroll to reach it').toBeInViewport();
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'false');
      await expect.poll(() => fromEnd(page), { message: 'the folded block leaves the pane at its end' }).toBeLessThanOrEqual(1);
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
      await expect.poll(() => seen(page, `early-${lines}`), { message: 'the latest output went out of view' }).toBe(true);
      await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
    });
  }

  const topOf = async (l: Locator) => (await l.boundingBox())!.y;
  const isOpen = (toggle: Locator, open: boolean) => expect(toggle).toHaveAttribute('aria-expanded', String(open));
  /** Presses a header's caret; how far the header moved on the screen, once everything has settled. */
  async function press(page: Page, toggle: Locator, open: boolean): Promise<number> {
    const before = await topOf(toggle);
    await toggle.click();
    await isOpen(toggle, open);
    await page.waitForTimeout(400);
    return Math.abs((await topOf(toggle)) - before);
  }

  test('at the end, an older block opened stays where it was pressed, and the next command is followed', async ({ page }) => {
    await open(page);
    await print(page, 'before', 200);
    await print(page, 'early', 10);
    await print(page, 'late', 5);
    await page.waitForTimeout(LONG_AFTER_MS);
    await wheelOver(page, scroller(page), 20_000);
    await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
    const toggle = caret(page, 'early');
    await expect(toggle).toBeInViewport();
    // Folding takes the lines below it away: the output keeps touching the command bar, so the header comes down.
    await toggle.click();
    await isOpen(toggle, false);
    await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
    await page.waitForTimeout(400);
    expect(await press(page, toggle, true), 'opening the block moved its header').toBeLessThanOrEqual(2);
    expect(await fromEnd(page), 'the reader is at the block they opened, not at the end').toBeGreaterThan(50);
    await runCommand(page, slowly('next', 60));
    await expect.poll(() => seen(page, 'next-60'), { timeout: 30_000, message: 'the next output ran on out of view' }).toBe(true);
  });

  test('at the end, an older block opened is not taken out of view by a command still printing below it', async ({ page }) => {
    await open(page);
    await print(page, 'before', 200);
    await print(page, 'early', 10);
    await runCommand(page, '1..14 | ForEach-Object { "late-$_"; Start-Sleep -Milliseconds 500 }');
    await expect(scroller(page)).toContainText('late-2', { timeout: 30_000 });
    const toggle = caret(page, 'early');
    await toggle.click();
    await isOpen(toggle, false);
    await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
    const before = await topOf(toggle);
    await toggle.click();
    await isOpen(toggle, true);
    await expect(scroller(page)).toContainText('late-14', { timeout: 30_000 });
    await page.waitForTimeout(400);
    // A line can land between the look and the press; the ten lines opened and those printed since cannot.
    expect(Math.abs((await topOf(toggle)) - before), 'the output below took the opened block away').toBeLessThan(45);
  });

  test('a reader who scrolled up stays where they are when they fold and open a finished block', async ({ page }) => {
    await open(page);
    for (const word of ['early', 'middle', 'late']) await print(page, word, 200);
    await page.waitForTimeout(LONG_AFTER_MS);
    for (const word of ['early', 'middle']) {
      const toggle = caret(page, word);
      await toggle.scrollIntoViewIfNeeded();
      await scroller(page).evaluate((el, y) => { el.scrollTop += y - el.getBoundingClientRect().top - 200; }, await topOf(toggle));
      await page.waitForTimeout(200);
      await expect.poll(() => fromEnd(page), { message: 'the reader must be away from the end' }).toBeGreaterThan(500);
      expect(await press(page, toggle, false), `folding ${word} moved its header`).toBeLessThanOrEqual(2);
      expect(await press(page, toggle, true), `opening ${word} moved its header`).toBeLessThanOrEqual(2);
    }
  });

  test('output that is drawn late moves only a reader who is at the end', async ({ page }) => {
    await open(page);
    for (const word of ['early', 'middle', 'late']) await print(page, word, 100);
    await page.waitForTimeout(LONG_AFTER_MS);
    // What a view that loads late does: the block grows, and nobody pressed anything.
    const grow = (word: string) => page.locator(`${active} .execution-block`).filter({ hasText: `ForEach-Object { "${word}-` }).first()
      .evaluate((el) => { const late = document.createElement('div'); late.style.height = '300px'; el.append(late); });
    const toggle = caret(page, 'middle');
    const settled = () => page.waitForTimeout(400);
    await wheelOver(page, scroller(page), 20_000);
    await expect.poll(() => fromEnd(page)).toBeLessThanOrEqual(1);
    await grow('late');
    await settled();
    expect(await fromEnd(page), 'the end went out of view').toBeLessThanOrEqual(1);

    // Up in the middle block: its header is above the view, and all of the early block with it.
    // The last thing pressed is the late block's caret (print), and that block has grown since: neither may bring the
    // reader back to it.
    await toggle.scrollIntoViewIfNeeded();
    await scroller(page).evaluate((el, y) => { el.scrollTop += y - el.getBoundingClientRect().top + 300; }, await topOf(toggle));
    await settled();
    const before = await topOf(toggle);
    for (const [word, where] of [['late', 'below'], ['early', 'above']] as const) {
      await grow(word);
      await settled();
      expect(Math.abs((await topOf(toggle)) - before), `growth ${where} the view moved the reader`).toBeLessThanOrEqual(2);
    }
  });

  test('entry at the top: opening an older finished block does not take the reader to the bottom', async ({ page }) => {
    await open(page);
    const entry = (at: 'top' | 'bottom') => page.evaluate(async (v) => {
      const m = (await import('/src/lib/stores/settings.svelte.ts' as string)) as
        { settingsStore: { setInputPosition(v: 'top' | 'bottom'): void } };
      m.settingsStore.setInputPosition(v);
    }, at);
    await entry('top');
    try {
      await print(page, 'early', 200);
      await print(page, 'late', 60);
      await page.waitForTimeout(LONG_AFTER_MS);
      const toggle = caret(page, 'early');
      await toggle.scrollIntoViewIfNeeded();
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'false');
      const top = (await toggle.boundingBox())!.y;
      await toggle.click();
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
      await page.waitForTimeout(500);
      expect(Math.abs((await toggle.boundingBox())!.y - top), 'opening the block moved the reader').toBeLessThanOrEqual(2);
    } finally {
      await entry('bottom');
    }
  });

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

  test('a queued command that starts does not move a user who scrolled up after submitting it', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    const submit = async (command: string) => { await textarea(page).fill(command); await textarea(page).press('Enter'); };
    await submit('Start-Sleep -Seconds 4; "first-done"');
    await expect(page.locator(`${active} .execution-block`)).toHaveCount(2);
    await submit(slowly('queued', 60));
    await expect(page.locator(`${active} .execution-block`)).toHaveCount(3);
    await scrollUp(page);
    const top = await scroller(page).evaluate((el) => el.scrollTop);
    await expect(scroller(page)).toContainText('queued-60', { timeout: 30_000 });
    expect(await scroller(page).evaluate((el) => el.scrollTop), 'the queued command pulled the view down').toBe(top);
  });

  test('scrolled up, a new inline terminal is followed as it grows', async ({ page }) => {
    await open(page);
    await print(page, 'early', 200);
    await scrollUp(page);
    await start(page, writeProgram('builder', 24, 100));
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
    await openRows(page);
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
    await start(page, writeProgram('claude', 5, 20));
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

  test('in a pane beside a terminal, a command goes back to its end, and the output above an agent is reachable', async ({ page }) => {
    await open(page);
    await page.setViewportSize({ width: 1900, height: 820 });
    await print(page, 'right', 200);
    const { console: shell } = await addTerminalBeside(page);
    await page.keyboard.press('Control+Alt+s');
    const right = page.locator(`[data-testid="layout-pane"][data-process-id="${shell}"]`).locator('[data-testid="pane-main"], [data-testid="pane-split"]');
    // An idle pane is drawn as a strip: move the border (its keys) until the console is drawn wide.
    await page.getByTestId('split-handle').focus();
    await expect(async () => {
      await page.keyboard.press('ArrowRight');
      expect((await right.boundingBox())?.width ?? 0).toBeGreaterThan(500);
    }).toPass({ timeout: 30_000, intervals: [100] });
    await page.waitForTimeout(800);
    await scrollUp(page, right);
    await runCommand(page, slowly('late', 60));
    await expect(right).toContainText('late-60', { timeout: 30_000 });
    await page.waitForTimeout(500);
    await shoot(page, 'follow-split');
    expect(await seen(page, 'late-60'), 'the new output ran on out of view').toBe(true);

    // Two agents in a narrow pane.
    await start(page, writeProgram('claude', 5, 20), right);
    await expect(agentBlock(page, right)).toHaveCount(1, { timeout: 45_000 });
    // An agent in a pane: the output above it is reachable there too.
    await start(page, writeProgram('claude', 5, 20), right);
    await expect(agentBlock(page, right)).toHaveCount(1, { timeout: 45_000 });
    await expect.poll(() => offView(agentBlock(page, right))).toBeLessThanOrEqual(2);
    await expectBlocksReachable(page);
    await wheelOver(page, right, 20_000);
    // Past the first agent's block, to the end of the command above it.
    await wheelOver(page, agentBlock(page, right).locator('[data-block-header]'), -700);
    await expect.poll(() => seen(page, 'late-60'), { message: 'the output above the agent cannot be scrolled to' }).toBe(true);
  });

  // ---- Several terminals in one column ("expanded to overlay each other") ----

  const header = (block: Locator) => block.locator('[data-block-header]');
  const headerInView = (block: Locator) => block.evaluate((el) => {
    const h = el.querySelector('[data-block-header]')!.getBoundingClientRect();
    const v = el.closest('.pane, .output-container')!.getBoundingClientRect();
    return h.top >= v.top - 1 && h.bottom <= v.bottom + 1;
  });

  for (const [shape, width, height] of [['normal', 1400, 820], ['short', 1400, 480], ['narrow', 820, 820]] as const) {
    test(`three terminals in one column never cover each other (${shape} window)`, async ({ page }) => {
      await open(page, height);
      await page.setViewportSize({ width, height });
      await print(page, 'early', 40);
      const dir = mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-'));
      await start(page, launcher(dir, 'monitor', `"${SCROLL_TUI}" ${randomUUID().slice(0, 8)} mouse`));
      await start(page, writeProgram('claude', 5, 20));
      await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
      await page.waitForTimeout(800);
      await shoot(page, `two-terminals-${shape}`);
      await expectBlocksReachable(page);
      const first = await agentBlock(page).getAttribute('data-execution-id');

      // A second agent takes the full size from the first: one at a time.
      await start(page, writeProgram('claude', 5, 20));
      await expect.poll(() => agentBlock(page).first().getAttribute('data-execution-id'), { timeout: 45_000 }).not.toBe(first);
      await expect(agentBlock(page)).toHaveCount(1);
      await page.waitForTimeout(800);
      await shoot(page, `three-terminals-${shape}`);
      console.log(shape, JSON.stringify(await blockProblems(page)));
      await expectBlocksReachable(page);
      expect(await headerInView(agentBlock(page)), 'the header of the terminal in use is out of view').toBe(true);
      const before = await size(agentBlock(page));
      await wheelOver(page, header(agentBlock(page)), -700);
      await page.waitForTimeout(600);
      await shoot(page, `three-terminals-scrolled-${shape}`);
      expect(await size(agentBlock(page))).toBe(before);

      // A program started after the agents: nothing is full size, and its own header stays in view.
      await start(page, launcher(mkdtempSync(join(e2eTmpdir(), 'beagle-earlier-output-')), 'viewer', `"${SCROLL_TUI}" ${randomUUID().slice(0, 8)} mouse`));
      const viewer = blockOf(page, 'viewer');
      // It is the focused card, never a 3-line glance and never the full view. It is a full-screen program, so the card
      // shows its whole screen and not 60 % of the list's view (console-cards.ts cardCeilingPx).
      const share = () => viewer.evaluate((el) => {
        const view = el.closest('.pane, .output-container')!.getBoundingClientRect().height;
        return { glance: !!el.querySelector('.inline-pty.card-glance'), share: el.getBoundingClientRect().height / view };
      });
      await expect.poll(async () => { const s = await share(); return !s.glance && s.share >= 0.5; }, { timeout: 30_000,
        message: 'the newest terminal is not the focused card' }).toBe(true);
      /** Px of what the program drew that the card does not show (the blank rows under it are left out), and its height. */
      const card = () => viewer.evaluate((el) => {
        const shown = el.querySelector('.inline-pty')!.getBoundingClientRect();
        const screen = el.querySelector('.inline-pty .xterm-screen')!.getBoundingClientRect();
        const t = (el.querySelector('.inline-pty .xterm') as HTMLElement & { __beagleXterm: { rows: number; buffer: { active: {
          viewportY: number; cursorY: number; getLine(i: number): { translateToString(trim: boolean): string } | undefined } } } }).__beagleXterm;
        const b = t.buffer.active;
        let last = b.cursorY;
        for (let i = 0; i < t.rows; i++) if (b.getLine(b.viewportY + i)?.translateToString(true)) last = Math.max(last, i);
        const drawnBottom = screen.top + (last + 1) * (screen.height / t.rows);
        return { drawn: last + 1, rows: t.rows, cut: Math.max(shown.top - screen.top, drawnBottom - shown.bottom), height: shown.height };
      });
      // Twenty lines, or every row it has where the window is too short for twenty.
      await expect.poll(async () => { const c = await card(); return c.drawn >= Math.min(20, c.rows); }, { message: 'the program has not drawn its lines' }).toBe(true);
      expect((await card()).rows, 'the program has too few rows for its window').toBeGreaterThanOrEqual(shape === 'short' ? 15 : 20);
      await expect.poll(async () => (await card()).cut, { message: "part of the program's screen is cut off" }).toBeLessThanOrEqual(1);
      // The standard terminal is 500 px (InlinePtyTerminal's .inline-pty), or its pane's height where that is less, as in
      // the short window. Full size follows the view instead.
      expect((await card()).height, 'a terminal started after the agents is taller than the standard one').toBeLessThanOrEqual(502);
      if (shape !== 'short')
        expect((await share()).share, 'a terminal started after the agents is drawn full size').toBeLessThan(0.9);
      await expect(agentBlock(page)).toHaveCount(0);
      await expectBlocksReachable(page);
      await expect.poll(() => headerInView(viewer), { message: 'the header of the terminal in use is out of view' }).toBe(true);

      // It ends: the full size goes back to the newest agent.
      await viewer.getByTestId('execution-stop').click();
      await expect(agentBlock(page)).toHaveCount(1, { timeout: 30_000 });
      await expectBlocksReachable(page);
    });
  }

  test('a terminal docked, shown from the dock and put back, and a reload, leave no terminal covered', async ({ page }) => {
    await open(page);
    await print(page, 'early', 40);
    for (let i = 0; i < 3; i++) await start(page, writeProgram('claude', 5, 20));
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 45_000 });
    await expectBlocksReachable(page);
    const live = page.locator(`${active} .exec-slot:not(.parked) .execution-block:has(.inline-pty:not(.exited))`);
    await expect(live).toHaveCount(3);
    const act = (what: 'dockTerminal' | 'mergeTerminal', id: string) => page.evaluate(async ({ what, id }) => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as { desktopStore: {
        activeDesktopId: string; dockTerminal(id: string): { ok: boolean; reason?: string; processId?: string };
        mergeTerminal(desktopId: string, id: string): { ok: boolean; reason?: string } } };
      return what === 'dockTerminal' ? desktopStore.dockTerminal(id) : desktopStore.mergeTerminal(desktopStore.activeDesktopId, id);
    }, { what, id });
    for (const n of [2, 1]) {
      const outcome = await act('dockTerminal', (await live.nth(n).getAttribute('data-execution-id'))!);
      expect(outcome.ok, outcome.reason).toBe(true);
    }
    const cards = page.locator('aside.dock-sidebar [data-testid="dock-card"]');
    await expect(cards).toHaveCount(2, { timeout: 15_000 });
    await expectBlocksReachable(page, DOCK_COLUMNS);
    await expectBlocksReachable(page);
    await page.setViewportSize({ width: 1000, height: 420 });
    await expectBlocksReachable(page, DOCK_COLUMNS);
    await page.setViewportSize({ width: 1400, height: 820 });

    const docked = (await cards.evaluateAll((els) => els.map((e) => e.getAttribute('data-process-id')!)));
    for (const id of docked) {
      const outcome = await act('mergeTerminal', id);
      expect(outcome.ok, outcome.reason).toBe(true);
    }
    await expect(live).toHaveCount(3, { timeout: 30_000 });
    await expect(agentBlock(page)).toHaveCount(1);
    await page.waitForTimeout(800);
    await shoot(page, 'undocked-back');
    await expectBlocksReachable(page);

    await page.goto('/');
    await expect(live).toHaveCount(3, { timeout: 60_000 });
    await expect(agentBlock(page)).toHaveCount(1, { timeout: 30_000 });
    await expectBlocksReachable(page);
  });
});
