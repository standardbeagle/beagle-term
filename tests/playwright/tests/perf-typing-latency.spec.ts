// e2e: linux
/**
 * From a key to its letter on the screen, in a shell on an SSH host behind a slow link, with three terminals beside it that never stop
 * writing. The target is in docs/design/typing-latency.md: BeagleTerm's part at most 50 ms in the middle, 100 ms at the 95th percentile.
 *
 * A MEASUREMENT, not a gate: what keeps the rule is TypingLatencyProbe, on a calculated clock. This one needs a quiet machine.
 *
 *   BEAGLE_E2E_PERF=1 tman e2e1 tests/perf-typing-latency.spec.ts
 *
 * Each letter counts from its key until it is in its place on the screen, drawn ahead of the echo or by it. `product` is the window's own
 * measure of the same (input-latency.ts). `blinks`: frames in which a letter was gone
 * again. `slow`: letters over 100 ms, each with the longest
 * time between two frames meanwhile; `gone`: what stood there when one was gone. `linkUsed`: the share of the link the busy terminals filled meanwhile. They end up in test-results/perf/typing-latency.jsonl. BEAGLE_PERF_LINKS="5:0,300:1" chooses links (round trip in ms : loss in %).
 */
import fs from 'node:fs';
import path from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, checkWorkspaceServer, closeAllSessions, focusXterm, readXtermContent, readXtermContentIn, sshFixtureSkipReason, textarea, waitForSession } from '../fixtures';
import { slowLink } from '../fixtures/slow-link';

const HOST = 'workspace://testuser@beagle-test-ssh';
const FIXTURE_PORT = 2232;
const LINKS = (process.env.BEAGLE_PERF_LINKS ?? '5:0,50:0,150:0,300:0,5:1,50:1,150:1,300:1').split(',').map((one) => one.split(':').map(Number));
const REPORT = path.resolve(process.cwd(), '../../test-results/perf/typing-latency.jsonl');
const KEY_EVERY_MS = 120;

type Summary = { count: number; p50Ms: number; p95Ms: number; maxMs: number } | null;

const measured = (page: Page): Promise<Summary> => page.evaluate(async () =>
  ((await import('/src/lib/terminal/input-latency-reporter.ts' as string)) as { inputLatency: { summary(): Summary } }).inputLatency.summary());

const TERMINALS = '.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)';
const MARK = 'typed-here';

/** The process in front, after bringing `processId` there. */
const inFront = (page: Page, processId?: string): Promise<string> => page.evaluate(async (id) => {
  const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string));
  if (id) desktopStore.foregroundProcess(desktopStore.activeDesktop.id, id);
  return desktopStore.activeDesktop.foregroundProcessId;
}, processId);

/** The terminal typed in, told by what it printed. A split moves it, and then its screen is painted anew. */
async function typedIn(page: Page): Promise<Locator> {
  const all = page.locator(TERMINALS);
  let found: Locator | undefined;
  await expect.poll(async () => {
    const texts = await Promise.all((await all.all()).map((t) => readXtermContentIn(t.locator('..'))));
    const n = texts.findIndex((text) => text.includes(MARK));
    found = n < 0 ? undefined : all.nth(n);
    return found ? '' : `no terminal says it is the one typed in: ${JSON.stringify(texts.map((t) => t.slice(-80)))}`;
  }, { timeout: 20_000 }).toBe('');
  return found!;
}

/**
 * From a key to its letter on the screen, by looking at the screen before each frame: the terminal's own row, and over it what is drawn
 * ahead. A letter counts only in its place, behind all those typed before it. Blanks are not looked for.
 */
async function watchLetters(page: Page): Promise<void> {
  await (await typedIn(page)).evaluate(async (el) => {
    const { typingQueues } = (await import('/src/lib/stores/typing-queues.svelte.ts' as string));
    /** What was typed into this terminal and what its session server said of it, the newest last. */
    const said: string[] = [];
    let processId = '';
    for (const what of ['type', 'answered', 'shown'] as const) {
      const was = typingQueues[what];
      typingQueues[what] = function (this: unknown, id: string, ...rest: unknown[]) {
        if (what === 'type') processId = id;
        if (id === processId) said.push(`${Math.round(performance.now())} ${what} ${JSON.stringify(rest)}`);
        said.splice(0, said.length - 40);
        return was.call(this, id, ...rest);
      };
    }
    const terminal = (el as HTMLElement & { __beagleXterm: { cols: number; rows: number; buffer: { active: { baseY: number; cursorX: number; cursorY: number; getLine(i: number): { translateToString(trim: boolean): string } | undefined } } } }).__beagleXterm;
    const letters = { took: [] as number[], lost: 0, blinks: 0, slow: [] as object[], gone: [] as object[], next };
    let [lastFrame, blinking] = [performance.now(), false];
    /** The times between frames of the last second: long ones are this machine's, not the link's. */
    let gaps: { at: number; ms: number }[] = [];
    let [typed, line] = ['', 0];
    let waiting: { typed: string; at: number }[] = [];
    /** All that has been on the screen of this line: it stays there. */
    let seen = '';
    function next() {
      letters.lost += waiting.length;
      [typed, waiting, seen] = ['', [], ''];
      line++;
    }
    (el as HTMLElement).addEventListener('keydown', (e) => {
      if (e.key.length !== 1 || e.ctrlKey) return;
      typed += e.key;
      if (e.key !== ' ') waiting.push({ typed, at: performance.now() });
    }, true);
    function look() {
      requestAnimationFrame(look);
      const now = performance.now();
      gaps = [...gaps.filter((g) => g.at > now - 1000), { at: now, ms: now - lastFrame }];
      lastFrame = now;
      if (!waiting.length && !seen) return;
      const buffer = terminal.buffer.active;
      const echoed = buffer.getLine(buffer.baseY + buffer.cursorY)?.translateToString(true) ?? '';
      let row = buffer.getLine(buffer.baseY + buffer.cursorY)?.translateToString(false) ?? '';
      const ahead = el.closest('.pty-container')?.parentElement?.querySelector('[data-testid="typing-at-cursor"] .line');
      if (ahead) {
        const screen = el.querySelector('.xterm-screen')!.getBoundingClientRect();
        const [box, height] = [ahead.getBoundingClientRect(), screen.height / terminal.rows];
        const col = Math.round((box.left - screen.left) / (screen.width / terminal.cols));
        // On another row it covers nothing of this one, and counts for nothing.
        if (Math.round((box.top - screen.top) / height) === buffer.cursorY)
          row = row.slice(0, col) + [...ahead.querySelectorAll('i')].map((i) => i.textContent).join('');
      }
      const gone = !!seen && !row.includes(seen);
      if (gone) letters.blinks++;
      if (gone && !blinking && letters.gone.length < 3) {
        const from = typingQueues.aheadOf(processId)?.from.map((f: { at: { row: number; col: number }; text: string }) => `${f.at.row}:${f.at.col} ${f.text}`);
        letters.gone.push({ seen, echoed, drawn: ahead?.textContent ?? null, cursor: `${buffer.cursorY}:${buffer.cursorX}`, from: from ?? null, now: Math.round(performance.now()), said: [...said] });
      }
      blinking = gone;
      waiting = waiting.filter((w) => {
        if (!row.includes(w.typed)) return true;
        seen = w.typed;
        if (line > 0) {
          letters.took.push(now - w.at);
          if (now - w.at > 100) letters.slow.push({ ms: Math.round(now - w.at), at: `${line}:${w.typed.length}`, by: echoed.includes(w.typed) ? 'echo' : 'ahead',
            frame: Math.round(Math.max(...gaps.filter((g) => g.at > w.at).map((g) => g.ms))) });
        }
        return false;
      });
    }
    look();
    (window as unknown as { __letters: typeof letters }).__letters = letters;
  });
}

/**
 * Three terminals that never stop writing, below the one typed in, which keeps the window's width. Their output cannot be made much
 * smaller. By the store, as a pane's Split does it: that has no command to give.
 */
async function busyBeside(page: Page, uri: string): Promise<void> {
  for (const [n, dir] of (['v', 'h', 'h'] as const).entries()) {
    await page.evaluate(async ({ uri, dir }) => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string));
      const desktop = desktopStore.activeDesktop;
      desktopStore.createPtyProcess(desktop.id, 'base64', ['/dev/urandom'], undefined,
        { source: { kind: 'ssh', uri }, beside: desktop.foregroundProcessId, split: { dir } });
    }, { uri, dir });
    await expect(page.locator(TERMINALS)).toHaveCount(n + 2, { timeout: 60_000 });
    // It has the keyboard, and the next one splits it.
    await expect.poll(async () => (await Promise.all((await page.locator(TERMINALS).all()).map((t) => readXtermContentIn(t.locator('..')))))
      .filter((text) => text.length > 2000).length, { timeout: 60_000, message: 'the busy terminals write' }).toBeGreaterThan(n);
  }
}

test.describe('typing on a slow link', () => {
  test.skip(process.env.BEAGLE_E2E_PERF !== '1', 'a measurement: BEAGLE_E2E_PERF=1 runs it');
  test.use({ viewport: { width: 1920, height: 1080 }, actionTimeout: 20_000 });

  let serverIsThere = false;
  test.afterEach(async () => { await closeAllSessions(); });

  for (const [n, [roundTrip, percent]] of LINKS.entries()) {
    test(`${n + 1}: ${roundTrip} ms, ${percent} % loss`, async ({ page }) => {
      test.skip(!(await checkSshFixture()) || !(await checkWorkspaceServer()), sshFixtureSkipReason());
      test.setTimeout(300_000);
      await closeAllSessions();
      // Over the fast link once: a session server that is not there yet is sent over it.
      if (!serverIsThere) {
        await waitForSession(page, `/?auto-session=${encodeURIComponent(HOST)}`);
        await closeAllSessions();
        serverIsThere = true;
      }

      const link = await slowLink(FIXTURE_PORT, { roundTrip, mbit: 10, loss: percent / 100 });
      try {
        await waitForSession(page, `/?auto-session=${encodeURIComponent(`${HOST}:${link.port}`)}`);
        await textarea(page).fill('/tile bash --norc --noprofile');
        await textarea(page).press('Enter');
        await expect(page.locator(TERMINALS)).toHaveCount(1, { timeout: 60_000 });
        await focusXterm(page);
        await page.keyboard.type(`echo ${MARK}`, { delay: KEY_EVERY_MS });
        await page.keyboard.press('Enter');
        await expect.poll(async () => (await readXtermContent(page)).split(MARK).length, { timeout: 60_000 }).toBeGreaterThan(2);

        const quiet = await inFront(page);
        await busyBeside(page, `${HOST}:${link.port}`);
        // To the front first: a quiet pane beside busy ones is a narrow strip, and its terminal shows nothing.
        await inFront(page, quiet);
        const terminal = await typedIn(page);
        await terminal.click({ position: { x: 20, y: 6 } });
        await expect(terminal.locator('.xterm-helper-textarea')).toBeFocused();

        await watchLetters(page);
        const [startedAt, before] = [performance.now(), link.brought()];
        // Words, a line of them deleted at its end. The first line, before the link is known, does not count.
        for (let line = 0; line < 4; line++) {
          const text = `the quick brown fox jumps over the lazy dog ${line}`;
          await page.keyboard.type(text, { delay: KEY_EVERY_MS });
          const shows = async () => (await readXtermContentIn((await typedIn(page)).locator('..'))).includes(text);
          await expect.poll(shows, { timeout: 30_000, message: 'the program shows the whole line, letter for letter' }).toBe(true);
          await page.evaluate(() => (window as unknown as { __letters: { next(): void } }).__letters.next());
          await page.keyboard.press('Control+u');
          await expect.poll(shows, { timeout: 30_000 }).toBe(false);
        }
        // How full the busy terminals kept the link: typing beside an idle one says nothing.
        const linkUsed = Math.round(((link.brought() - before) * 8) / (performance.now() - startedAt) / 10_000 * 100) / 100;
        // With 300 ms and loss, TypingLatencyProbe calculates about a half.
        expect(linkUsed, 'the share of the link that was used').toBeGreaterThan(0.3);
        const seen = await page.evaluate(() => (window as unknown as { __letters: { took: number[]; lost: number; blinks: number; slow: object[]; gone: object[] } }).__letters);
        expect(seen.lost, 'letters that were never seen').toBe(0);
        const took = seen.took.sort((a, b) => a - b);
        expect(took.length).toBeGreaterThan(90);
        const of = (share: number) => Math.round(took[Math.ceil(took.length * share) - 1]);
        const typing = { letters: took.length, p50: of(0.5), p95: of(0.95), max: of(1), blinks: seen.blinks, linkUsed, product: await measured(page), slow: seen.slow, gone: seen.gone };
        const line = JSON.stringify({ label: process.env.BEAGLE_PERF_LABEL ?? '', roundTrip, lossPercent: percent, ...typing });
        console.log(`[typing-latency] ${line}`);
        fs.mkdirSync(path.dirname(REPORT), { recursive: true });
        fs.appendFileSync(REPORT, `${line}\n`);
      } finally {
        await closeAllSessions();
        await link.close();
      }
    });
  }
});
