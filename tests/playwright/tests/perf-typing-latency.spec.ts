// e2e: linux
/**
 * From a key to its letter on the screen, in a shell on an SSH host behind a slow link, with three terminals beside it that never stop
 * writing. The target is in docs/design/typing-latency.md: BeagleTerm's part at most 50 ms in the middle, 100 ms at the 95th percentile.
 *
 * A MEASUREMENT, not a gate: what keeps the rule is TypingLatencyProbe, on a calculated clock. This one needs a quiet machine.
 *
 *   BEAGLE_E2E_PERF=1 tman e2e1 tests/perf-typing-latency.spec.ts
 *
 * The numbers are the window's own (input-latency.ts): the last 128 keys, each until its letter was drawn, ahead of the echo or by it.
 * They end up in test-results/perf/typing-latency.jsonl. BEAGLE_PERF_LINKS="5:0,300:1" chooses links (round trip in ms : loss in %).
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

/** The terminal typed in, told by what it printed. */
async function typedIn(page: Page): Promise<Locator> {
  const all = page.locator(TERMINALS);
  for (let i = 0; i < await all.count(); i++)
    if ((await readXtermContentIn(all.nth(i).locator('..'))).includes(MARK)) return all.nth(i);
  throw new Error('no terminal on the screen says it is the one typed in');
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

  for (const [roundTrip, percent] of LINKS) {
    test(`${roundTrip} ms, ${percent} % loss`, async ({ page }) => {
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

        await busyBeside(page, `${HOST}:${link.port}`);
        const terminal = await typedIn(page);
        await terminal.click({ position: { x: 20, y: 6 } });
        await expect(terminal.locator('.xterm-helper-textarea')).toBeFocused();

        // Words, a line of them deleted now and then. The first keys, before the echo's time is known, leave the 128 that count.
        for (let line = 0; line < 4; line++) {
          await page.keyboard.type('the quick brown fox jumps over the lazy dog and', { delay: KEY_EVERY_MS });
          await page.keyboard.press('Control+u');
          await page.waitForTimeout(KEY_EVERY_MS);
        }
        // What was typed went where it was meant to: the last line is there, or its removal is.
        expect(await readXtermContentIn((await typedIn(page)).locator('..'))).toContain(MARK);
        const typing = await measured(page);
        expect(typing?.count).toBeGreaterThan(60);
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
