// e2e: linux and windows: starts a .cmd program there
/**
 * A full-screen program's frame is shown from its top row, in a console card as in a terminal.
 *
 * Reported as "when I run /usage the top is appearing cut off the screen". Claude Code (its fullscreen TUI) draws
 * /usage on the alternate screen as one frame as tall as the terminal: its title on row 1, the tabs on row 4, the
 * rows below down to the last one, and the cursor parked back on the tabs. A native terminal shows all of it.
 *
 * With another item live in the console, the focused card is a window of 60 % of the list (docs/features/cli.md,
 * Decision 2) slid up so the last drawn row sits at its bottom (`cardWindow`). That is right for a shell's scrolling
 * output, whose newest lines are at the bottom, and wrong for a full-screen frame: the window held the frame's
 * bottom 60 % and the title and tabs were above it, out of sight, with nothing to scroll to (the alternate screen has
 * no scrollback). Nothing about it is specific to claude: any program that draws a tall frame on the alternate screen
 * lost its top the same way.
 *
 * The program is a replay of the recorded bytes, figures made up (fixtures/mock-usage-replay.js, 28x100). It is the newest of
 * two live terminals, so it is the focused card; the other one is a quiet program started first. The test reads
 * where xterm drew the frame's first and last rows and asks the page what is at those points: the row must be inside
 * the console's view AND the topmost thing there (not under the card's header, not clipped by the card).
 *
 * Screenshots go to `test-results/tall-frame-shots/` at the repository root.
 */

import { test, expect, type Page } from '@playwright/test';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { closeAllSessions, isWindows, runCommand, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const SHOTS = resolve(__dirname, '../../../test-results/tall-frame-shots');
const REPLAY = resolve(__dirname, '../fixtures/mock-usage-replay.js');
/** Rows the recorded frame fills. */
const FRAME_ROWS = 28;

const tmps: TestTempDir[] = [];
const freshDir = (prefix: string): TestTempDir => {
  const dir = testTempDir(prefix);
  tmps.push(dir);
  return dir;
};

/** An executable named `name` in a fresh directory that runs `node <args>`; returns its path. */
function launcher(name: string, args: string): string {
  const path = freshDir('tall-frame').file(isWindows ? `${name}.cmd` : name);
  writeFileSync(path, isWindows ? `@node ${args}\r\n` : `#!/bin/sh\nexec node ${args}\n`);
  if (!isWindows) chmodSync(path, 0o755);
  return path.replace(/\\/g, '/');
}

function quietProgram(): string {
  const js = freshDir('tall-quiet').file('quiet.js');
  writeFileSync(js, `process.stdout.write('quiet-ready\\r\\n'); setInterval(() => {}, 60000);\n`);
  return launcher('quiet', `"${js}"`);
}

interface RowSeen { text: string; inView: boolean; onTop: boolean; hit: string | null }
interface FrameView { rows: number; cols: number; buffer: string; top: RowSeen; last: RowSeen }

/** Where the replayed frame's first and last rows are, and whether each can be seen. */
async function frameView(page: Page): Promise<FrameView | null> {
  return page.evaluate(({ sel, frameRows }) => {
    type Line = { translateToString(trim?: boolean): string };
    type Xterm = { rows: number; cols: number; buffer: { active: { type: string; viewportY: number; getLine(i: number): Line | undefined } } };
    for (const el of Array.from(document.querySelectorAll<HTMLElement>(`${sel} .xterm`))) {
      const t = (el as HTMLElement & { __beagleXterm?: Xterm }).__beagleXterm;
      const buf = t?.buffer.active;
      if (!t || !buf || !buf.getLine(3)?.translateToString(true).includes('Settings')) continue;
      const screen = el.querySelector<HTMLElement>('.xterm-screen')!.getBoundingClientRect();
      const cell = screen.height / t.rows;
      const scroller = (el.closest('.pane, .output-container') as HTMLElement).getBoundingClientRect();
      const seen = (row: number): RowSeen => {
        const y = screen.top + (row - buf.viewportY) * cell + cell / 2;
        const x = screen.left + Math.min(40, screen.width / 2);
        const hit = document.elementFromPoint(x, y);
        return {
          text: buf.getLine(row)?.translateToString(true).trim() ?? '',
          inView: y >= scroller.top && y <= scroller.bottom,
          onTop: !!hit && el.contains(hit),
          hit: hit ? `${hit.tagName.toLowerCase()}.${[...hit.classList].join('.')}` : null,
        };
      };
      return { rows: t.rows, cols: t.cols, buffer: buf.type, top: seen(0), last: seen(frameRows - 1) };
    }
    return null;
  }, { sel: active, frameRows: FRAME_ROWS });
}

async function anyTerminalHas(page: Page, text: string): Promise<boolean> {
  return page.evaluate(({ sel, text }) => Array.from(document.querySelectorAll<HTMLElement>(`${sel} .xterm`)).some((el) => {
    const buf = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }).__beagleXterm?.buffer.active;
    for (let i = 0; buf && i < buf.length; i++) if (buf.getLine(i)?.translateToString(true).includes(text)) return true;
    return false;
  }), { sel: active, text });
}

/** What each terminal on the desktop holds, for a failure's message: its trace is gone with the machine it ran on. */
async function terminalsHold(page: Page): Promise<string> {
  return page.evaluate((sel) => Array.from(document.querySelectorAll<HTMLElement>(`${sel} .xterm`)).map((el) => {
    type Buffer = { type: string; length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined };
    const t = (el as HTMLElement & { __beagleXterm?: { rows: number; cols: number; buffer: { active: Buffer } } }).__beagleXterm;
    if (!t) return 'no terminal';
    const buf = t.buffer.active;
    const lines = Array.from({ length: buf.length }, (_, i) => buf.getLine(i)?.translateToString(true) ?? '');
    return `${t.cols}x${t.rows} ${buf.type}\n${lines.map((l, i) => `${i}: ${l}`).filter((l) => !/: $/.test(l)).join('\n')}`;
  }).join('\n---\n') || 'no terminals', active);
}

async function shoot(page: Page, name: string) {
  mkdirSync(SHOTS, { recursive: true });
  await page.screenshot({ path: join(SHOTS, `${name}.png`) });
}

test.describe('a full-screen frame taller than its card', () => {
  test.setTimeout(180_000);
  test.afterEach(async () => {
    await closeAllSessions().catch(() => {});
    for (const dir of tmps.splice(0)) dir.dispose();
  });

  test('the focused card shows the frame from its top row (Claude Code /usage)', async ({ page }) => {
    await closeAllSessions();
    // A running card's terminal is 500px (31 rows of 16px): more than the 28 rows the recording fills, while 60 % of
    // the console's view at this height is ~23 rows, and the whole frame still fits in the view.
    await page.setViewportSize({ width: 1280, height: 800 });
    await waitForSession(page, '/?auto-session');

    await runCommand(page, `/x ${quietProgram()}`);
    await expect.poll(() => anyTerminalHas(page, 'quiet-ready'), { timeout: 45_000 }).toBe(true);
    await runCommand(page, `/x ${launcher('usage-replay', `"${REPLAY}"`)}`);

    await expect.poll(async () => (await frameView(page))?.last.text ?? '', {
      timeout: 45_000, message: 'the replayed /usage frame never reached the terminal',
    }).toContain('claude').catch(async (error: Error) => {
      throw new Error(`${error.message}\nThe terminals hold:\n${await terminalsHold(page)}`);
    });
    // Let the card settle (its window is applied a frame after the output), then look.
    await page.waitForTimeout(1500);
    await shoot(page, 'usage-in-focused-card');
    const view = (await frameView(page))!;
    console.log(`[tall-frame] ${JSON.stringify(view)}`);

    expect(view.buffer, 'the replay is a full-screen (alternate screen) program').toBe('alternate');
    expect(view.rows, 'precondition: the terminal has the rows the frame was recorded at').toBeGreaterThanOrEqual(FRAME_ROWS);
    expect(view.cols).toBeGreaterThanOrEqual(100);
    expect(view.top.text, 'row 1 is the dialog title').toContain('~/work/project');
    expect(view.top, `the frame's top row is cut off (${view.top.hit} is drawn there)`).toMatchObject({ inView: true, onTop: true });
    expect(view.last, `the frame's last row is cut off (${view.last.hit} is drawn there)`).toMatchObject({ inView: true, onTop: true });
  });
});
