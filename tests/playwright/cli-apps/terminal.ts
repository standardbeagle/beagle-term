import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import type { Page } from '@playwright/test';
import { test as base, expect } from '../fixtures/shared';
import { closeAllSessions, readXtermContent, textarea, waitForSession, xtermContainer } from '../fixtures';
import type { TestTempDir } from '../fixtures/temp';
import { judgePicture, quarterPicture, type Grid } from './picture';
import { PROGRAMS_DIR } from './programs';

export { expect };

/** The one terminal on screen: xterm's own object, which the dev build puts on its element. */
const TERMINAL = '.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)';

/** How long a started program has to draw. */
const DRAW_MS = 20_000;

/** A program running in a real BeagleTerm terminal, and everything that went past between the two. */
export class Terminal {
  /** What the program wrote, as Latin-1, so that one character is one byte. */
  written = '';
  /** What the terminal sent it: replies to its queries, and keys. */
  sent = '';

  constructor(readonly page: Page, private readonly dir: TestTempDir) {
    page.on('websocket', (socket) => {
      socket.on('framereceived', ({ payload }) => { this.written += terminalBytes(payload, 'process:output'); });
      socket.on('framesent', ({ payload }) => { this.sent += terminalBytes(payload, 'process:input'); });
    });
  }

  /** Puts a file in the program's folder and returns its path. */
  file(name: string, content: string | Buffer): string {
    const path = this.dir.file('work', name);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, content);
    return path;
  }

  /** Puts a settings file where the program looks (`~/.config/<name>`; the home folder is the test's own). */
  config(name: string, content: string): void {
    const path = this.dir.file('home', '.config', name);
    mkdirSync(dirname(path), { recursive: true });
    writeFileSync(path, content);
  }

  /** The test picture, as `picture.png` in the program's folder. */
  picture(): string {
    return this.file('picture.png', quarterPicture());
  }

  /**
   * Runs `script` (bash) in a new terminal, in the program's folder. The environment is what BeagleTerm gives every
   * terminal, with two changes: the installed programs come first on PATH, and HOME is empty, so nobody's settings
   * decide a result. It starts once the window answers, as it would from a shell's prompt: started with the terminal
   * itself, a program can look before the terminal knows its size in pixels (README.md, "Found by this suite"). When it
   * ends it prints `ended-<exit status>` and the terminal stays open.
   */
  async run(script: string): Promise<void> {
    mkdirSync(this.dir.file('home', '.config'), { recursive: true });
    mkdirSync(this.dir.file('work'), { recursive: true });
    const launcher = this.dir.file('program');
    writeFileSync(launcher, [
      '#!/bin/bash',
      `export PATH='${join(PROGRAMS_DIR, 'bin')}':"$PATH" HOME='${this.dir.file('home')}' LANG=C.UTF-8 LC_ALL=C.UTF-8`,
      'unset XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_CACHE_HOME EDITOR VISUAL PAGER FZF_DEFAULT_OPTS NO_COLOR',
      `cd '${this.dir.file('work')}' || exit 1`,
      `printf '\\033[5n'; read -rs -d n -t 20 || { echo 'the window never answered'; exit 1; }`,
      '(', script, ')',
      `printf '\\nended-%s\\n' "$?"`,
      'while :; do sleep 60; done',
      '',
    ].join('\n'), { mode: 0o755 });
    await textarea(this.page).fill(`/x ${launcher}`);
    await textarea(this.page).press('Enter');
    await expect(xtermContainer(this.page), 'the terminal never opened').toBeVisible({ timeout: 30_000 });
  }

  /** Waits for text on the screen. */
  async shows(text: string | RegExp, timeout = DRAW_MS): Promise<void> {
    const pattern = typeof text === 'string' ? new RegExp(text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) : text;
    await expect.poll(() => readXtermContent(this.page), { timeout, message: `the terminal never showed ${text}` }).toMatch(pattern);
  }

  /** Waits for the program to end with `status`. */
  async ends(status = 0): Promise<void> {
    await this.shows(/ended-\d+/);
    expect(await readXtermContent(this.page), 'the exit status').toContain(`ended-${status}`);
  }

  /** Waits for the program to have written `sequence`, for example the start of an image. */
  async wrote(sequence: string | RegExp, what: string): Promise<void> {
    await expect.poll(() => (typeof sequence === 'string' ? this.written.includes(sequence) : sequence.test(this.written)),
      { timeout: DRAW_MS, message: `the program never wrote ${what}` }).toBe(true);
  }

  /** Waits for the test picture to be on the screen, whole and the right way round. */
  async showsPicture(how: 'image' | 'cells', timeout = DRAW_MS): Promise<void> {
    let grid: Grid = [];
    try {
      await expect.poll(async () => judgePicture(grid = await this.grid(), how), { timeout }).toBe('shown');
    } catch (error) {
      throw new Error(`the picture is not on the screen as ${how}: ${judgePicture(grid, how)}\n${grid.join('\n')}\n${error}`);
    }
  }

  /** Presses keys in the terminal, one after the other (Playwright's names, or a text to type). */
  async press(...keys: string[]): Promise<void> {
    // Not with a click, as focusXterm does: these programs take the mouse, and would act on it.
    await this.page.locator(TERMINAL).locator('.xterm-helper-textarea').focus();
    for (const key of keys) {
      if (/^(.|[A-Z][a-z]+\+.+|F\d+|Enter|Escape|Tab|Arrow\w+)$/.test(key)) await this.page.keyboard.press(key);
      else await this.page.keyboard.type(key);
    }
  }

  /**
   * Loads the page again: a new, empty window attaches to the program that kept running, and the session server paints
   * what it holds of the screen.
   */
  async reattach(): Promise<void> {
    await this.page.goto('/');
    await expect(xtermContainer(this.page), 'the terminal did not come back').toBeVisible({ timeout: 30_000 });
  }

  /** The visible rows, a letter per cell (see {@link Grid}). An image's cell is judged by the pixels drawn there. */
  private grid(): Promise<Grid> {
    return this.page.evaluate((selector) => {
      type Cell = {
        getChars(): string; isBgRGB(): boolean; isFgRGB(): boolean; isInverse(): number;
        getBgColor(): number; getFgColor(): number;
      };
      type Images = { extractTileAtBufferCell(x: number, y: number): HTMLCanvasElement | undefined };
      type Xterm = {
        rows: number; cols: number;
        buffer: { active: { viewportY: number; getLine(y: number): { getCell(x: number): Cell | undefined } | undefined } };
        _addonManager: { _addons: { instance: Partial<Images> }[] };
      };
      const terminal = (document.querySelector(selector) as (HTMLElement & { __beagleXterm?: Xterm }) | null)?.__beagleXterm;
      if (!terminal) return [];
      const images = terminal._addonManager._addons.map((a) => a.instance).find((a) => a.extractTileAtBufferCell) as Images | undefined;
      if (!images) throw new Error('the terminal has no image addon');
      const letter = (r: number, g: number, b: number): string => {
        const [hr, hg, hb] = [r, g, b].map((v) => v > 170);
        const [lr, lg, lb] = [r, g, b].map((v) => v < 85);
        return hr && lg && lb ? 'r' : lr && hg && lb ? 'g' : lr && lg && hb ? 'b' : hr && hg && lb ? 'y' : '.';
      };
      const ofRgb = (rgb: number) => letter((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
      const { active } = terminal.buffer;
      const grid: string[] = [];
      for (let y = active.viewportY; y < active.viewportY + terminal.rows; y++) {
        let row = '';
        for (let x = 0; x < terminal.cols; x++) {
          const tile = images.extractTileAtBufferCell(x, y);
          if (tile && tile.width > 0 && tile.height > 0) {
            const p = tile.getContext('2d')!.getImageData(tile.width >> 1, tile.height >> 1, 1, 1).data;
            row += p[3] < 128 ? '.' : letter(p[0], p[1], p[2]).toUpperCase();
            continue;
          }
          const cell = active.getLine(y)?.getCell(x);
          if (!cell) { row += '.'; continue; }
          // A block or sextant character paints with the foreground; under any other the background is what is seen.
          // Inverse video swaps the two.
          const block = /^[\u2580-\u259f\u{1fb00}-\u{1fbff}]$/u.test(cell.getChars());
          const foreground = block !== !!cell.isInverse();
          const painted = foreground
            ? cell.isFgRGB() ? ofRgb(cell.getFgColor()) : '.'
            : cell.isBgRGB() ? ofRgb(cell.getBgColor()) : '.';
          row += painted;
        }
        grid.push(row);
      }
      return grid;
    }, TERMINAL);
  }
}

/** The bytes of a `process:output` or `process:input` frame, or ''. */
function terminalBytes(payload: string | Buffer, type: string): string {
  const text = payload.toString();
  if (!text.includes(type)) return '';
  try {
    const message = JSON.parse(text) as { type?: string; payload?: { data?: string } };
    return message.type === type ? Buffer.from(message.payload?.data ?? '', 'base64').toString('latin1') : '';
  } catch {
    return '';
  }
}

/** Each test gets a terminal of its own: a new page, no other session, and nothing left behind. */
export const test = base.extend<{ terminal: Terminal }>({
  terminal: async ({ page, tempDir }, use, testInfo) => {
    testInfo.skip(process.platform !== 'linux', 'the cli-apps suite runs on Linux only');
    await closeAllSessions();
    await page.setViewportSize({ width: 1280, height: 900 });
    const terminal = new Terminal(page, tempDir);
    await waitForSession(page, '/?auto-session');
    try {
      await use(terminal);
    } finally {
      if (testInfo.status !== testInfo.expectedStatus) {
        const traffic = { sent: terminal.sent.slice(-2_000), written: terminal.written.slice(-20_000) };
        const path = testInfo.outputPath('traffic.json');
        writeFileSync(path, JSON.stringify(traffic, null, 1));
        await testInfo.attach('traffic.json', { path, contentType: 'application/json' });
      }
      await closeAllSessions();
    }
  },
});

/**
 * Something BeagleTerm does not do yet. Everything before this call must pass: the program ran and asked for the
 * feature. From here on the test is expected to fail, and it fails the run when it passes, which is the day the gap is
 * closed: then remove the call, keep the check, and update the table in README.md.
 */
export async function knownGap(what: string, check: () => Promise<void>): Promise<void> {
  test.fail(true, `known gap: ${what}`);
  await check();
}
