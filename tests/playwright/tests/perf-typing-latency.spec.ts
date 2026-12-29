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
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, checkWorkspaceServer, closeAllSessions, focusXterm, readXtermContent, sshFixtureSkipReason, textarea, waitForSession } from '../fixtures';
import { slowLink } from '../fixtures/slow-link';

const HOST = 'workspace://testuser@beagle-test-ssh';
const FIXTURE_PORT = 2232;
const LINKS = (process.env.BEAGLE_PERF_LINKS ?? '5:0,50:0,150:0,300:0,5:1,50:1,150:1,300:1').split(',').map((one) => one.split(':').map(Number));
const REPORT = path.resolve(process.cwd(), '../../test-results/perf/typing-latency.jsonl');
const KEY_EVERY_MS = 120;

type Summary = { count: number; p50Ms: number; p95Ms: number; maxMs: number } | null;

const measured = (page: Page): Promise<Summary> => page.evaluate(async () =>
  ((await import('/src/lib/terminal/input-latency-reporter.ts' as string)) as { inputLatency: { summary(): Summary } }).inputLatency.summary());

async function tile(page: Page, command: string, tiles: number): Promise<void> {
  await textarea(page).fill(`/tile ${command}`);
  await textarea(page).press('Enter');
  await expect(page.locator('.desktop-content:not(.hidden) .xterm:not(.exec-slot.parked *)')).toHaveCount(tiles, { timeout: 60_000 });
}

test.describe('typing on a slow link', () => {
  test.skip(process.env.BEAGLE_E2E_PERF !== '1', 'a measurement: BEAGLE_E2E_PERF=1 runs it');
  test.use({ viewport: { width: 1920, height: 1080 } });

  let serverIsThere = false;
  test.afterEach(async () => { await closeAllSessions(); });

  for (const [roundTrip, percent] of LINKS) {
    test(`${roundTrip} ms, ${percent} % loss`, async ({ page }) => {
      test.skip(!(await checkSshFixture()) || !(await checkWorkspaceServer()), sshFixtureSkipReason());
      test.setTimeout(420_000);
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
        // The one typed in comes first, so that it is the first terminal on the screen (focusXterm, readXtermContent).
        await tile(page, 'bash --norc --noprofile', 1);
        // Cannot be made much smaller, and never ends.
        for (const tiles of [2, 3, 4]) await tile(page, 'base64 /dev/urandom', tiles);
        await focusXterm(page);
        await page.keyboard.type('echo ready', { delay: KEY_EVERY_MS });
        await page.keyboard.press('Enter');
        await expect.poll(async () => (await readXtermContent(page)).match(/ready/g)?.length ?? 0, { timeout: 60_000 }).toBeGreaterThanOrEqual(2);

        // Words, a line of them deleted now and then. The first keys, before the echo's time is known, leave the 128 that count.
        for (let line = 0; line < 4; line++) {
          await page.keyboard.type('the quick brown fox jumps over the lazy dog and', { delay: KEY_EVERY_MS });
          await page.keyboard.press('Control+u');
          await page.waitForTimeout(KEY_EVERY_MS);
        }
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
