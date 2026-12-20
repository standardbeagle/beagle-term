/**
 * What waits for an agent follows it when it is resumed (docs/features/process-messaging.md), as the user sees it:
 * an agent asks, its terminal ends, the question's card stays answerable and says the answer is kept, the user
 * answers by clicking, and the terminal that resumes the conversation is given that answer, once.
 *
 * The agent is a program named `claude` (`fixtures/fake-claude-resumable`), built here beside a bctl from source:
 * the daemon knows its conversation from the command it started it with (`--session-id`, then `--resume`). The
 * lifecycle and its races are the statewalk models' (tests/Statewalk/models/follow-*.kdl).
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const queue = (page: Page) => page.getByTestId('question-queue');
const card = (page: Page) => queue(page).locator('[data-testid="post-card"]');

/** The text of every terminal on the active desktop. */
const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

/**
 * A daemon running elevated keeps no resume records unless the user opted in (ResumePolicy), so it knows no
 * conversation and the question ends with its terminal. The Windows E2E boxes run elevated.
 */
function runsElevated(): boolean {
  if (!isWindows) return process.getuid?.() === 0;
  try {
    execFileSync('net', ['session'], { stdio: 'ignore', timeout: 10_000 });
    return true;
  } catch {
    return false;
  }
}
const elevated = runsElevated() && process.env.BEAGLE_RESUME_ALLOW_ELEVATED !== '1';

let dir = '';
const program = (name: string) => join(dir, isWindows ? `${name}.exe` : name);

test.beforeAll(() => {
  if (elevated) return;
  test.setTimeout(240_000);
  dir = mkdtempSync(join(e2eTmpdir(), 'beagle-resumed-'));
  const build = (name: string, cwd: string, what: string) =>
    execFileSync('go', ['build', '-o', program(name), what], { cwd, timeout: 180_000, stdio: 'pipe' });
  build('bctl', resolve(__dirname, '../../../tools/bctl'), '.');
  build('claude', resolve(__dirname, '../fixtures/fake-claude-resumable'), 'main.go');
});

test.afterEach(async () => {
  await closeAllSessions().catch(() => {});
});

/** Runs the agent in a tile of its own. */
async function startAgent(page: Page, option: string, conversation: string): Promise<void> {
  const before = await processTabs(page).count();
  if (!(await textarea(page).isVisible())) {
    await processTabs(page).filter({ hasText: 'PowerShell' }).first().click();
    await expect(textarea(page)).toBeVisible({ timeout: 10_000 });
  }
  // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
  await textarea(page).fill(`/tile ${program('claude').replace(/\\/g, '/')} ${option} ${conversation}`);
  await textarea(page).press('Enter');
  await expect.poll(() => processTabs(page).count(), { timeout: 30_000 }).toBeGreaterThan(before);
}

/** Opens the queue on the question titled `title`; another spec's may be waiting before it. */
async function showQuestion(page: Page, title: string): Promise<void> {
  await expect(page.getByTestId('questions-pill')).toBeVisible({ timeout: 30_000 });
  if (!(await queue(page).isVisible())) await page.getByTestId('questions-queue-open').click();
  await expect(queue(page)).toBeVisible();
  for (let i = 0; i < 12 && !(await queue(page).innerText()).includes(title); i++) {
    await queue(page).getByTestId('question-queue-next').click();
  }
  await expect(card(page)).toContainText(title, { timeout: 15_000 });
}

test('an answer given after the agent ended reaches the terminal that resumes its conversation, once', async ({ page }) => {
  test.skip(elevated, 'an elevated daemon keeps no resume records (BEAGLE_RESUME_ALLOW_ELEVATED)');
  test.setTimeout(240_000);
  const conversation = randomUUID();
  const title = `Ship build ${conversation.slice(0, 6)}?`;
  writeFileSync(join(dir, 'question.txt'), title);

  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  await startAgent(page, '--session-id', conversation);
  await expect.poll(() => screens(page), { timeout: 60_000, message: 'the agent never asked' }).toContain('asked');
  console.log(`the agent ${(await screens(page)).match(/asked \(refused \d+ times first\)/)?.[0]}`);
  await showQuestion(page, title);
  await expect(card(page).getByTestId('post-awaits'), 'its agent still runs').toHaveCount(0);

  // The agent's program ends, and its terminal with it. Nobody has resumed the conversation.
  writeFileSync(join(dir, 'end'), '');
  await expect(card(page).getByTestId('post-awaits'), 'the card never said what becomes of the answer')
    .toContainText('Your answer is kept', { timeout: 30_000 });
  await expect(card(page)).toContainText(title);

  await card(page).getByRole('button', { name: /Ship it/ }).first().click();
  await card(page).getByTestId('post-send').click();
  await expect(queue(page).filter({ hasText: title }), 'the answer was not taken').toHaveCount(0, { timeout: 15_000 });
  if (await queue(page).isVisible()) await page.keyboard.press('Escape');
  await expect(queue(page)).toBeHidden({ timeout: 10_000 });

  await startAgent(page, '--resume', conversation);
  await expect.poll(() => screens(page), { timeout: 60_000, message: 'the resumed agent never heard the answer' }).toContain('heard ship');
  await expect.poll(() => screens(page), { timeout: 30_000 }).toMatch(/then (nothing|more)/);
  expect(await screens(page), 'the answer was given twice').toContain('then nothing');
});
