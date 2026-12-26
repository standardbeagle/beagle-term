// e2e: linux
/**
 * A program that asks its terminal something reads one reply, however many windows show the terminal.
 *
 * Every window's terminal replies by itself. With two windows open the program read the first reply, and the second stood in front
 * of the next command as typed text (`4;18R4;18R`). Each order of the replies is in the model
 * (tests/Statewalk/models/checked/one-reply.kdl); only this has two real terminals, which must name a question alike, also when
 * one is narrower and has the cursor on another row.
 */
import { test, expect, type Page } from '@playwright/test';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { testTempDir, type TestTempDir } from '../fixtures/temp';

test.skip(process.platform === 'win32', 'the Windows console answers a program itself');

let tmp: TestTempDir | undefined;
test.afterAll(async () => {
  await closeAllSessions();
  tmp?.dispose();
});

const terminalText = (page: Page) => page.evaluate(() => {
  type Term = { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
  const out: string[] = [];
  for (const el of Array.from(document.querySelectorAll('.xterm'))) {
    const buffer = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm?.buffer.active;
    for (let i = 0; buffer && i < buffer.length; i++) out.push(buffer.getLine(i)?.translateToString(true) ?? '');
  }
  return out.join('\n');
});

/** Playwright takes terminal codes out of what it prints, and a failure would show nothing. */
const readable = (s: string) => s.replaceAll('\x1b', '<ESC>');

/** Every input this window sent that it says is a reply, decoded. */
function repliesOf(page: Page): string[] {
  const replies: string[] = [];
  page.on('websocket', (ws) => ws.on('framesent', (f) => {
    const text = String(f.payload);
    if (!text.includes('process:input') || !text.includes('"answers"')) return;
    const { payload } = JSON.parse(text) as { payload: { data: string } };
    replies.push(readable(Buffer.from(payload.data, 'base64').toString('latin1')));
  }));
  return replies;
}

test('two windows show a terminal, and its program reads one reply to each question', async ({ page, context }) => {
  test.setTimeout(180_000);
  const token = randomUUID().slice(0, 8);
  tmp = testTempDir('one-reply');
  const [script, go, read] = [tmp.file('ask.sh'), tmp.file('go'), tmp.file('read')];
  // Two questions alike in one write and one more later, then everything that was typed for five seconds.
  writeFileSync(script, [
    'stty raw -echo',
    `printf 'ready-${token}\\r\\n'`,
    `while [ ! -e '${go}' ]; do sleep 0.1; done`,
    `(sleep 1; printf '\\033[4;18H\\033[6n\\033[6n'; sleep 1; printf '\\033[5;1H\\033[6n') &`,
    `timeout --foreground 7 cat > '${read}'`,
    `printf '\\033[8;1Hdone-${token}'`,
    'sleep 600',
    ''
  ].join('\n'));

  await closeAllSessions();
  const first = repliesOf(page);
  await waitForSession(page, '/?auto-session');
  await textarea(page).fill(`/tile sh ${script}`);
  await textarea(page).press('Enter');
  await expect.poll(() => terminalText(page), { timeout: 60_000 }).toContain(`ready-${token}`);

  const other = await context.newPage();
  const second = repliesOf(other);
  await other.goto('/');
  await expect.poll(() => terminalText(other), { timeout: 60_000 }).toContain(`ready-${token}`);
  writeFileSync(go, '');
  await expect.poll(() => terminalText(other), { timeout: 60_000 }).toContain(`done-${token}`);

  const asked = ['<ESC>[4;18R', '<ESC>[4;18R', '<ESC>[5;1R'];
  // Both terminals replied to all three; without that this test would say nothing.
  expect(first).toEqual(asked);
  expect(second).toEqual(asked);
  expect(existsSync(read) && readable(readFileSync(read, 'latin1'))).toBe(asked.join(''));
});

/** The columns of the terminal that shows `text`. */
const colsOf = (page: Page, text: string) => page.evaluate((t) => {
  type Term = { cols: number; buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } };
  for (const el of Array.from(document.querySelectorAll('.xterm'))) {
    const term = (el as HTMLElement & { __beagleXterm?: Term }).__beagleXterm;
    for (let i = 0; term && i < term.buffer.active.length; i++)
      if (term.buffer.active.getLine(i)?.translateToString(true).includes(t)) return term.cols;
  }
  return 0;
}, text);

test('two windows of different widths: the program reads one place for its cursor', async ({ page, context }) => {
  test.setTimeout(180_000);
  const token = randomUUID().slice(0, 8);
  tmp?.dispose();
  tmp = testTempDir('one-reply-widths');
  const [script, go, read] = [tmp.file('ask.sh'), tmp.file('go'), tmp.file('read')];
  // A line that breaks once more in the narrow window, and the question under it.
  writeFileSync(script, [
    'stty raw -echo',
    `printf 'ready-${token}\\r\\n'`,
    `printf '%0100d\\r\\n' 0`,
    `while [ ! -e '${go}' ]; do sleep 0.1; done`,
    `(sleep 1; printf '\\033[6n') &`,
    `timeout --foreground 5 cat > '${read}'`,
    `printf 'done-${token}'`,
    'sleep 600',
    ''
  ].join('\n'));

  await closeAllSessions();
  const first = repliesOf(page);
  await waitForSession(page, '/?auto-session');
  await textarea(page).fill(`/tile sh ${script}`);
  await textarea(page).press('Enter');
  await expect.poll(() => terminalText(page), { timeout: 60_000 }).toContain(`ready-${token}`);
  const other = await context.newPage();
  const second = repliesOf(other);
  await other.goto('/');
  await expect.poll(() => terminalText(other), { timeout: 60_000 }).toContain(`ready-${token}`);

  await page.setViewportSize({ width: 800, height: 720 });
  await expect.poll(() => colsOf(page, `ready-${token}`), { timeout: 20_000 }).toBeLessThan(100);
  expect(await colsOf(other, `ready-${token}`)).toBeGreaterThan(100);
  writeFileSync(go, '');
  await expect.poll(() => terminalText(other), { timeout: 60_000 }).toContain(`done-${token}`);

  // Each had its own place for the cursor; without that this test would say nothing.
  expect([first.length, second.length]).toEqual([1, 1]);
  expect(first[0]).not.toBe(second[0]);
  // The narrow window sized the terminal last, so its place is the program's, whichever window replied first.
  expect(existsSync(read) && readable(readFileSync(read, 'latin1'))).toBe(first[0]);
});
