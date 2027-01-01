// e2e: linux
import { test, expect, type Page } from '@playwright/test';
import { chmodSync, writeFileSync } from 'node:fs';
import { addDesktop, closeAllSessions, tabs, textarea, waitForSession } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { dockCards } from '../fixtures/dock';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

/**
 * What a program prints while something else is in front of its terminal is there when the terminal comes back, and stays
 * there while the program goes on.
 *
 * Behind a tab, on another desktop and docked, a tile keeps its terminal. Moved into a pane beside something, it is made
 * anew: it attaches with the size of its pane, and its pane is still moving. When the session server's repaint came, the
 * terminal had other rows and columns than the repaint was drawn for. Its cursor then stood on the wrong row, and the next
 * lines were written over the last ones (repaint-size.ts). Here the answers of the session server come late and the window
 * changes meanwhile, so that happens every time and not now and then.
 */
const ACTIVE = '.desktop-content:not(.hidden)';
const LATE_MS = 600;

test.setTimeout(120_000);
test.use({ actionTimeout: 20_000 });
let temp: TestTempDir | undefined;
test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
  temp?.dispose();
  temp = undefined;
});

/** Every line the terminal on screen holds, from its first to the last that is not empty: a wrapped one is one line. */
const linesOf = (page: Page) => page.evaluate((active) => {
  type Row = { isWrapped: boolean; translateToString(trim: boolean): string };
  type Xterm = { buffer: { active: { length: number; getLine(i: number): Row | undefined } } };
  for (const el of document.querySelectorAll<HTMLElement & { __beagleXterm?: Xterm }>(`${active} .inline-pty .xterm`)) {
    if (!el.__beagleXterm || el.getBoundingClientRect().width < 50) continue;
    const buffer = el.__beagleXterm.buffer.active;
    const lines: string[] = [];
    for (let i = 0; i < buffer.length; i++) {
      const row = buffer.getLine(i)!;
      if (row.isWrapped && lines.length > 0) lines.push(lines.pop()! + row.translateToString(false));
      else lines.push(row.translateToString(false));
    }
    const text = lines.map((line) => line.trimEnd());
    while (text.at(-1) === '') text.pop();
    return text;
  }
  return [];
}, ACTIVE);

/** Long enough to wrap in a pane that is half the window. */
const REST = 'measured, in a line that is longer than a narrow pane is wide and so takes two rows there';
const lines = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => `line ${from + i} ${REST}`);

/** A program that prints 30 lines, and 3 more each time it is told to; the first time it is told to, a panel opens over it. */
async function start(page: Page, panel: boolean) {
  temp = testTempDir('hidden-output');
  const program = temp.file('measure');
  const print = (from: number, to: number) => `for i in $(seq ${from} ${to}); do echo "line $i ${REST}"; done`;
  const told = (name: string) => `while [ ! -e '${temp!.file(name)}' ]; do sleep 0.05; done`;
  writeFileSync(program, ['#!/bin/bash', print(1, 30),
    ...(panel ? [`'${buildBctl()}' surface post speed --kind markdown --placement panel --title Speed --data '{"markdown":"fast"}' >/dev/null`] : []),
    told('behind'), print(31, 33), told('back'), print(34, 36), 'sleep 600', ''].join('\n'));
  chmodSync(program, 0o755);

  let late = false;
  const attached: number[] = [];
  await page.routeWebSocket(/\/ws/, (ws) => {
    const server = ws.connectToServer();
    ws.onMessage((message) => {
      if (String(message).includes('"process:attach"')) attached.push(Date.now());
      server.send(message);
    });
    server.onMessage((message) => { if (late) setTimeout(() => ws.send(message), LATE_MS); else ws.send(message); });
  });
  await closeAllSessions();
  await page.setViewportSize({ width: 1700, height: 440 });
  await waitForSession(page, '/?auto-session');
  // A tile: its terminal has as many rows as its pane holds. A block in the console keeps its height.
  await textarea(page).fill(`/tile ${program}`);
  await textarea(page).press('Enter');
  const tell = (name: string) => writeFileSync(temp!.file(name), '');
  return {
    printBehind: async () => { tell('behind'); await page.waitForTimeout(700); },
    /** Brings the terminal back with `show`, and the window gets higher and narrower before the session server's answer is there. */
    comesBack: async (show: () => Promise<void>, { anew, width = 900 }: { anew: boolean; width?: number }) => {
      const before = attached.length;
      late = true;
      await show();
      if (anew) await expect.poll(() => attached.length, { message: 'the terminal did not attach', intervals: [20] }).toBeGreaterThan(before);
      await page.setViewportSize({ width, height: 800 });
      await expect.poll(async () => (await linesOf(page)).at(-1), { timeout: 20_000 }).toBe(lines(33, 33)[0]);
      await page.waitForTimeout(LATE_MS + 400); // the new size is told and answered
      tell('back');
      await expect.poll(async () => (await linesOf(page)).some((line) => line.startsWith('line 36 ')), { timeout: 20_000 }).toBe(true);
      // None is missing, and no empty one stands between them.
      expect(await linesOf(page)).toEqual(lines(1, 36));
    },
  };
}

const panelTab = (page: Page) => page.locator(`${ACTIVE} [data-testid="pane-tab"][data-tab-kind="surface"]`);
const shown = (page: Page) => expect.poll(async () => (await linesOf(page)).at(-1), { timeout: 30_000 }).toBe(lines(30, 30)[0]);

test('a panel in front that is moved into a pane beside it', async ({ page }) => {
  const program = await start(page, true);
  await expect(panelTab(page)).toHaveAttribute('aria-selected', 'true', { timeout: 60_000 });
  await program.printBehind();
  await panelTab(page).hover();
  await panelTab(page).getByTestId('pane-tab-peel').click();
  await program.comesBack(() => page.getByTestId('pane-tab-peel-pane-right').click(), { anew: true, width: 1700 }); // its pane gets narrow by itself
});

test('a panel in front, and its own tab chosen again', async ({ page }) => {
  const program = await start(page, true);
  await expect(panelTab(page)).toHaveAttribute('aria-selected', 'true', { timeout: 60_000 });
  await program.printBehind();
  await program.comesBack(() => page.locator(`${ACTIVE} [data-testid="pane-tab"][data-tab-kind="cli"] .glyph.own`).click(), { anew: false });
});

test('another desktop in front', async ({ page }) => {
  const program = await start(page, false);
  await shown(page);
  await addDesktop(page);
  await program.printBehind();
  await program.comesBack(() => tabs(page).first().click(), { anew: false });
});

test('docked', async ({ page }) => {
  const program = await start(page, false);
  await shown(page);
  await page.locator(`${ACTIVE} .exec-slot:not(.parked) .execution-block`).last().getByTestId('pane-dock').click();
  await expect(dockCards(page)).toHaveCount(1);
  await program.printBehind();
  await program.comesBack(() => dockCards(page).locator('.dock-restore').first().click(), { anew: false });
});
