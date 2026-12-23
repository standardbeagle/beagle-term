// e2e: windows: not yet tried on Linux
/**
 * One terminal tile in two windows (AGENTS.md, "A tile's command is started once"): the user opens a second window
 * just after `/tile`, when the tile is on its desktop and its command has not started. Both windows ask for it. The command
 * runs once, and both show that run.
 *
 * Each window's request is held between the window and the backend until the other has made its own, so both were made for a
 * tile that nobody had started. Each order of what happens to the two requests is in the model
 * (tests/Statewalk/models/tile-start-race.kdl); only this shows two pages and a real program, and counts its runs.
 */
import { test, expect, type Page, type WebSocketRoute } from '@playwright/test';
import { existsSync, readFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;

/** Every live terminal on the page, by the text in its buffer. */
async function terminalTexts(page: Page): Promise<string> {
  return page.evaluate(() => {
    type Term = { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
    const out: string[] = [];
    for (const el of Array.from(document.querySelectorAll('.xterm'))) {
      const buffer = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm?.buffer.active;
      for (let i = 0; buffer && i < buffer.length; i++) out.push(buffer.getLine(i)?.translateToString(true) ?? '');
    }
    return out.join('\n');
  });
}

let tmp: TestTempDir | undefined;
test.afterAll(async () => {
  await closeAllSessions();
  tmp?.dispose();
});

test('a window opened before a new tile has started shows the one run of its command', async ({ page, context }) => {
  test.setTimeout(180_000);
  const token = randomUUID().slice(0, 8);
  tmp = testTempDir('one-start');
  const runs = tmp.file('runs.txt');
  const ran = () => (existsSync(runs) ? readFileSync(runs, 'utf8').trim().split(/\s+/) : []);
  // Says which run it is, in the file and on the screen.
  const script = `Add-Content -LiteralPath ${psQuote(runs)} -Value $PID; Write-Host "ran-${token}-$PID."`;
  const encoded = Buffer.from(script, 'utf16le').toString('base64');

  /** The requests to start this tile's command on their way out, by window. */
  const asked: Array<{ window: string; send: () => void }> = [];
  const holdStarts = (p: Page, window: string) => p.routeWebSocket(/\/ws$/, (ws: WebSocketRoute) => {
    const server = ws.connectToServer();
    server.onMessage((m) => ws.send(m));
    ws.onMessage((m) => {
      const text = String(m);
      const starts = text.includes(encoded) && (JSON.parse(text) as { type?: string }).type === 'process:spawn';
      if (starts) asked.push({ window, send: () => server.send(m) });
      else server.send(m);
    });
  });

  await closeAllSessions();
  await holdStarts(page, 'first');
  await waitForSession(page, '/?auto-session');
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded}`);
  await textarea(page).press('Enter');
  await expect.poll(() => asked.map((a) => a.window), { timeout: 60_000, message: 'the first window never started the tile' })
    .toEqual(['first']);

  const other = await context.newPage();
  await holdStarts(other, 'second');
  await other.goto('/');
  await expect.poll(() => asked.map((a) => a.window), { timeout: 60_000, message: 'the second window never asked for the tile' })
    .toEqual(['first', 'second']);
  expect(ran(), 'the command ran before anybody was let through').toEqual([]);
  for (const a of asked) a.send();

  // Each window shows a run by its process: the same one, and the only one.
  const shown = async (p: Page) => [...(await terminalTexts(p)).matchAll(new RegExp(`ran-${token}-(\\d+)\\.`, 'g'))].map((m) => m[1]);
  for (const p of [page, other]) {
    await expect.poll(async () => (await shown(p)).length, { timeout: 60_000, message: 'a window does not show the command' }).toBeGreaterThan(0);
  }
  expect(ran(), 'the command ran more than once').toHaveLength(1);
  expect(new Set([...(await shown(page)), ...(await shown(other))])).toEqual(new Set(ran()));
});
