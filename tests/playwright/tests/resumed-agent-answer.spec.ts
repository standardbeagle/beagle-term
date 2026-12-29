// e2e: linux and windows: sets up its programs another way there
/**
 * What waits for an agent follows it when it is resumed (docs/features/process-messaging.md), as the user sees it:
 * an agent asks, the user answers by clicking, its terminal ends before it read that, and the terminal that resumes
 * the conversation is given the answer, once. Or its terminal ends first: the question's card stays answerable and
 * says what becomes of the answer, which goes on to an item of the project's backlog. Or the user dismisses the
 * question then, and the resumed agent is told that.
 *
 * The agent is a program named `claude` (`fixtures/fake-claude-resumable`), built here beside a bctl from source:
 * the daemon knows its conversation from the command it started it with (`--session-id`, then `--resume`). The
 * lifecycle and its races are the statewalk models' (tests/Statewalk/models/follow-*.kdl).
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { CLIP, filmed, say, shot } from '../fixtures/film';
import { goneFromPanel, pickOption, pressesCount, showQuestion } from '../fixtures/questions';

const active = '.desktop-content:not(.hidden)';
const processTabs = (page: Page) => page.locator('.children[data-active] [data-testid="process-row"]');
const queue = (page: Page) => page.getByTestId('notice-column');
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

/** An agent asks, and its question is on screen. */
async function askAs(page: Page, conversation: string, title: string, route: 'round' | 'notice'): Promise<void> {
  for (const left of ['end', 'summary.txt']) rmSync(join(dir, left), { force: true });
  writeFileSync(join(dir, 'question.txt'), title);
  if (route === 'notice') writeFileSync(join(dir, 'summary.txt'), title);

  await closeAllSessions();
  await page.goto('/?auto-session');
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  await startAgent(page, '--session-id', conversation);
  await expect.poll(() => screens(page), { timeout: 60_000, message: 'the agent never asked' }).toContain(`asked a ${route}`);
  console.log(`the agent ${(await screens(page)).match(/asked a \w+ \(refused \d+ times first\): \S+/)?.[0]}`);
  await showQuestion(page, title);
  await expect(card(page).getByTestId('post-awaits'), 'its agent still runs').toHaveCount(0);
}

/** Its program ends with its terminal, and the card says what becomes of an answer. */
async function endAsker(page: Page): Promise<void> {
  writeFileSync(join(dir, 'end'), '');
  await expect(card(page).getByTestId('post-awaits'), 'the card never said what becomes of the answer')
    .toContainText('Your answer goes on to its backlog item, or to a new one', { timeout: 30_000 });
}

/** Its program ends with its terminal after the user answered: the window hears that its agent can be resumed. */
async function endAnswered(page: Page, title: string): Promise<void> {
  writeFileSync(join(dir, 'end'), '');
  await expect.poll(() => page.evaluate(async (title) => {
    const { posts } = (await import('/src/lib/stores/posts.svelte.ts' as string)) as { posts: { all: { title: string | null; awaitsResume: boolean }[] } };
    return posts.all.find((p) => p.title === title)?.awaitsResume;
  }, title), { timeout: 30_000, message: 'the agent never ended' }).toBe(true);
}

// How it was asked must not matter: only a title and choices (a protocol round), or with a summary (a notice).
for (const route of ['round', 'notice'] as const) {
  test(`an answer the agent ended without reading reaches the terminal that resumes its conversation, once (${route})`, async ({ page }) => {
    test.skip(elevated, 'an elevated daemon keeps no resume records (BEAGLE_RESUME_ALLOW_ELEVATED)');
    test.setTimeout(240_000);
    const conversation = randomUUID();
    const title = `Ship build ${conversation.slice(0, 6)}?`;
    await askAs(page, conversation, title, route);

    // A round has a form of its own on the card.
    if (route === 'round') await pickOption(card(page).locator('[data-testid="post-round-option"][data-option="ship"]'));
    else await pickOption(card(page).getByRole('button', { name: /Ship it/ }).first());
    await card(page).getByTestId(route === 'round' ? 'post-round-send' : 'post-send').click({ timeout: 15_000 });
    await goneFromPanel(page, title, 'the question is still asked');
    await endAnswered(page, title);

    await startAgent(page, '--resume', conversation);
    await expect.poll(() => screens(page), { timeout: 60_000, message: 'the resumed agent never heard the answer' }).toContain('heard ship');
    await expect.poll(() => screens(page), { timeout: 30_000 }).toMatch(/then (nothing|more)/);
    expect(await screens(page), 'the answer was given twice').toContain('then nothing');
  });
}

test('a question dismissed after its agent ended is gone, and the resumed agent is told so', async ({ page }) => {
  test.skip(elevated, 'an elevated daemon keeps no resume records (BEAGLE_RESUME_ALLOW_ELEVATED)');
  test.setTimeout(240_000);
  const conversation = randomUUID();
  const title = `Drop build ${conversation.slice(0, 6)}?`;
  await askAs(page, conversation, title, 'round');
  await endAsker(page);
  await expect(card(page)).toContainText(title);

  await pressesCount(page);
  await card(page).getByRole('button', { name: 'Dismiss', exact: true }).click();
  await goneFromPanel(page, title, 'the question is still asked');

  await startAgent(page, '--resume', conversation);
  await expect.poll(() => screens(page), { timeout: 60_000, message: 'the resumed agent was not told' }).toContain('told dismissed');
});

const ask = <T>(page: Page, type: string, payload: Record<string, unknown>, results: string[] = []) => page.evaluate(async ({ type, payload, results }) => {
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request: (t: string, p: unknown, o: unknown) => Promise<unknown> };
  return request(type, payload, { timeoutMs: 60_000, ...(results.length ? { resultTypes: results } : {}) });
}, { type, payload, results }) as Promise<T>;

test('an answer given after the agent ended goes on as an item of its backlog', async ({ page: first, browser, baseURL }) => {
  test.skip(elevated, 'an elevated daemon keeps no resume records (BEAGLE_RESUME_ALLOW_ELEVATED)');
  test.setTimeout(240_000);
  type Item = { id: string; title: string; project: string; answers?: { text: string }[] };
  const conversation = randomUUID();
  const project = CLIP ? 'orchard' : `orchard-${conversation.slice(0, 8)}`;
  const title = CLIP ? 'Ship the new search today?' : `Ship build ${conversation.slice(0, 6)}?`;
  const repo = join(dir, project);
  mkdirSync(repo);
  execFileSync('git', ['init', '-q', repo]);
  for (const left of ['end', 'summary.txt']) rmSync(join(dir, left), { force: true });
  writeFileSync(join(dir, 'question.txt'), title);
  writeFileSync(join(dir, 'summary.txt'), 'All checks passed.');

  await first.goto('/?auto-session');
  await expect(textarea(first)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });
  const items = async () => (await ask<{ items: Item[] }>(first, 'backlog:list', {})).items.filter((i) => i.project.includes(project));
  // A paused backlog starts no agent, whatever is put into it.
  await ask(first, 'backlog:pause', {});
  const film = await filmed(browser, baseURL);
  const page = film ?? first;
  try {
    const sessionManagerId = await first.evaluate(async () => {
      const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
        desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null } };
      return desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    });
    await ask(first, 'process:spawn', { sessionManagerId, command: program('claude'), args: ['--session-id', conversation], cwd: repo, cols: 100, rows: 30, usePty: true }, ['process:spawned']);
    await expect(page.getByTestId('questions-queue-open').or(queue(page)).first()).toBeVisible({ timeout: 60_000 });
    await showQuestion(page, title);
    await say(page, 'An agent asks a question and waits for the answer.');
    await shot(page, '1-asked');

    await endAsker(page);
    await say(page, 'Then its terminal ends. The question stays, and says what becomes of your answer.', 7);
    await shot(page, '2-ended');

    await pickOption(card(page).getByRole('button', { name: /Ship it/ }).first());
    await say(page, 'You answer as always.', 4);
    await card(page).getByTestId('post-send').click({ timeout: 15_000 });
    await expect.poll(async () => (await items()).map((i) => i.title), { timeout: 30_000, message: 'no item carries the answer' }).toEqual([`Answered: ${title}`]);
    await goneFromPanel(page, title, 'the question is still asked');

    await page.getByRole('tab', { name: /^Projects/ }).click();
    await page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }).click();
    const frame = page.getByTestId('plan-frame');
    await frame.getByTestId('plan-project-name').filter({ hasText: project }).first().click({ timeout: 60_000 });
    await expect(frame.getByText(`Answered: ${title}`).first()).toBeVisible({ timeout: 30_000 });
    await expect(frame.getByTestId('project-answers'), 'a carried answer is still listed as taken by nobody').toHaveCount(0);
    await say(page, 'Nobody is left to hear it, so the project gets a task that carries the question and your answer.', 8);
    await shot(page, '3-handed-on');
    await say(page, 'The next agent starts with both, word for word. Your answer approves only what was asked.', 8);

    const [item] = await items();
    expect(item.answers).toHaveLength(1);
    expect(item.answers![0].text).toContain(title);
    expect(item.answers![0].text).toContain('Ship it');
  } finally {
    await film?.context().close();
    for (const i of await items().catch(() => [])) await ask(first, 'backlog:remove', { id: i.id }).catch(() => {});
    await ask(first, 'backlog:resume', {}).catch(() => {});
  }
});
