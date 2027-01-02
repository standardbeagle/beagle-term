// e2e: linux
/**
 * What finished work shows for itself, against the real session server: a stand-in agent's item, proof handed in with the
 * real bctl, chosen in Settings, looked at, sent back and accepted in the window and on the phone. Then the project's work is summed up; no
 * writing program runs here, and the page says so.
 *
 * BEAGLE_E2E_CLIP=<folder> also films the window, with captions (fixtures/film.ts).
 */
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import fs from 'node:fs';
import { devices, type Browser, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, openSettings, resetAppState } from '../fixtures/index';
import { buildBctl } from '../fixtures/bctl';
import { CLIP, filmed, say, shot } from '../fixtures/film';
import { TINY_FILM } from '../fixtures/tiny-film';

const ask = <T>(page: Page, type: string, payload: Record<string, unknown> = {}) => page.evaluate(async ({ type, payload }) => {
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request: (t: string, p: unknown, o: unknown) => Promise<unknown> };
  return request(type, payload, { timeoutMs: 30_000 });
}, { type, payload }) as Promise<T>;

/** One act on the page: a hidden or covered button fails there, not when the whole test is over. */
const STEP = 30_000;

type Item = { id: string; state: string; processId?: string };

/** As the user's own shell, outside every terminal: it may hand in for any item. */
function bctl(...args: string[]): string {
  const env: NodeJS.ProcessEnv = { ...process.env, BEAGLETERM_INSTANCE: process.env.BEAGLE_E2E_INSTANCE ?? 'e2e', UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e' };
  for (const own of ['BEAGLE_PROCESS_ID', 'BEAGLE_PROCESS_TOKEN', 'TMUX', 'TMUX_PANE']) delete env[own];
  return execFileSync(buildBctl(), args, { env, encoding: 'utf8', timeout: 60_000 });
}

const page = (title: string, body: string) => `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>${title}</title><style>
body{font:16px/1.5 system-ui;margin:0 auto;padding:24px;max-width:46em}h1{font-size:1.5em}td,th{padding:4px 14px 4px 0;text-align:left}</style></head><body><h1>${title}</h1>${body}</body></html>`;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
  delete iphone.defaultBrowserType;
  const phone = await (await browser.newContext({ ...iphone, baseURL })).newPage();
  await phone.goto('/m/?scopes=agents');
  phone.setDefaultTimeout(STEP);
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

async function openProject(window: Page, name: string) {
  await window.getByRole('tab', { name: /^Projects/ }).click();
  await window.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }).click();
  const frame = window.getByTestId('plan-frame');
  await frame.getByTestId('plan-project-name').filter({ hasText: name }).first().click({ timeout: 60_000 });
  return frame;
}

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test('finished work is looked at, sent back and accepted, in the window and on the phone', async ({ localPage, browser, baseURL, tempDir }) => {
  test.setTimeout(300_000);
  localPage.setDefaultTimeout(STEP);
  await resetAppState(localPage);
  const project = CLIP ? 'orchard' : `orchard-${randomUUID().slice(0, 8)}`;
  const repo = tempDir.file(project);
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);
  execFileSync('git', ['-C', repo, '-c', 'user.name=Sam', '-c', 'user.email=sam@example.com', '-c', 'commit.gpgsign=false', 'commit', '-q', '--allow-empty', '-m', 'Start']);
  const file = (name: string, data: string | Buffer) => { const at = tempDir.file(name); fs.writeFileSync(at, data); return at; };

  const { item } = await ask<{ item: Item }>(localPage, 'backlog:add', { cwd: repo, agent: 'agy', prompt: 'Make the search find a file in a second' });
  const read = async () => (await ask<{ items: Item[] }>(localPage, 'backlog:list')).items.find((i) => i.id === item.id);
  const state = async () => (await read())?.state;
  let window = localPage;
  let phone: Page | null = null;
  try {
    await expect.poll(state, { timeout: 90_000, message: 'the stand-in agent never ran' }).toBe('running');
    bctl('proof', 'add', item.id, 'video', file('demo.webm', Buffer.from(TINY_FILM.split(',')[1], 'base64')), '--shows', 'The new search finds a file in a second');
    bctl('proof', 'add', item.id, 'report', file('report.html', page('Search answers in a second', '<p>Anyone who looks for a file waits one second instead of four. Measured on 20 searches in a made-up project.</p>')), '--shows', 'What is better, and for whom');
    bctl('proof', 'add', item.id, 'press-release', file('facts.md', 'A search took 4 seconds and takes 1 second now (20 searches, made-up project).\n'), '--shows', 'The facts');
    // The stand-in reads until its input ends; then it has ended well, and the user says that the work is on main.
    await expect.poll(async () => {
      const now = await read();
      if (now?.state === 'running' && now.processId) {
        // It may end between the look and the key.
        try { bctl('term', 'key', now.processId, 'ctrl-d'); } catch (error) { console.log(`[proof] ${String(error).split('\n')[1] ?? error}`); }
      }
      return now?.state;
    }, { timeout: 60_000, intervals: [2_000], message: 'its session never ended' }).toBe('finished');
    await ask(localPage, 'backlog:finish', { id: item.id, landed: true });

    window = (await filmed(browser, baseURL)) ?? localPage;
    window.setDefaultTimeout(STEP);
    await openSettings(window);
    const settings = window.getByRole('dialog', { name: /Settings/i });
    await settings.getByRole('navigation', { name: 'Settings categories' }).getByRole('button', { name: 'Finished work' }).click();
    const wish = (kind: string) => settings.getByTestId(`proof-wish-${kind}`);
    await expect(wish('video')).toHaveValue('when-it-applies', { timeout: 30_000 });
    await expect(wish('presentation')).toHaveValue('always');
    await expect(wish('report')).toHaveValue('always');
    await expect(wish('press-release')).toHaveValue('when-it-applies');
    await say(window, 'You choose what finished work brings, for a computer, a project or one task.', 6);
    const kept = async () => (await ask<{ hosts: Array<{ result?: { wishes: Record<string, string> } }> }>(localPage, 'proof:settings')).hosts[0]?.result?.wishes.video;
    await wish('video').selectOption('always');
    await expect.poll(kept, { message: 'the choice was not kept' }).toBe('always');
    await wish('video').selectOption('when-it-applies');
    await expect.poll(kept).toBe('when-it-applies');
    await settings.getByRole('button', { name: 'Close settings' }).click();
    await say(window, 'An agent has finished a task. Its proof is on the project’s page.', 5);
    const frame = await openProject(window, project);
    await frame.locator('[data-tab="tasks"]').click({ timeout: 30_000 });
    await frame.getByRole('button', { name: 'Backlog', exact: true }).click();
    await frame.getByTestId('work-show-finished').click();
    const row = frame.getByTestId('work-row').filter({ hasText: 'Make the search find' });
    await expect(row.getByTestId('row-proof')).toContainText('proof missing: presentation', { timeout: 30_000 });
    await say(window, 'You asked for a presentation too, so the task says that it is missing.', 6);
    await row.getByRole('button').first().click();
    const proof = window.getByTestId('plan-detail').getByTestId('proof');
    await expect(proof).toHaveAttribute('data-stage', 'missing');
    await expect(proof.locator('[data-kind=presentation][data-missing]')).toContainText('did not say why');

    await proof.getByTestId('proof-open-video').click();
    await expect.poll(() => proof.getByTestId('proof-video').evaluate((v: HTMLVideoElement) => v.duration), { timeout: 30_000 }).toBeGreaterThan(15);
    await proof.getByTestId('proof-video').evaluate((v: HTMLVideoElement) => v.play());
    await say(window, 'The video plays right there.', 6);
    await proof.getByTestId('proof-open-report').click();
    await expect(proof.locator('iframe').contentFrame().getByText('waits one second instead of four')).toBeVisible({ timeout: 30_000 });
    await say(window, 'So does the report. It runs sealed off from the rest of the window.', 6);
    await shot(window, 'report');

    // No stand-in writes here: said in words, and never a text that looks like one.
    const draft = proof.getByTestId('proof-draft');
    await expect(draft).toHaveAttribute('data-stage', 'unwritten', { timeout: 60_000 });
    await expect(draft).toContainText('Unwritten:');
    await expect(draft.getByTestId('proof-draft-read')).toHaveCount(0);

    await proof.getByTestId('proof-send-back').click();
    await proof.getByTestId('proof-comment').fill('Please add the presentation.');
    await say(window, 'Not enough? Send it back with a comment.', 5);
    await proof.getByTestId('proof-send').click();
    await expect(proof).toHaveAttribute('data-stage', 'sentBack', { timeout: 60_000 });
    await expect(proof.locator('blockquote')).toHaveText('Please add the presentation.');
    // The stand-in has no conversation to go on with.
    await expect(window.getByTestId('plan-detail')).toContainText('its agent was not told');
    await say(window, 'The comment goes to its agent. This one’s session is gone, and the page says so.', 7);

    bctl('proof', 'add', item.id, 'presentation', file('slides.html', page('Search, before and after', '<table><tr><th>Before</th><td>4 s</td></tr><tr><th>After</th><td>1 s</td></tr></table>')), '--shows', 'Before and after, with figures');
    await expect(proof).toHaveAttribute('data-stage', 'handedIn', { timeout: 60_000 });

    phone = await openPhone(browser, baseURL);
    const notice = phone.getByTestId('mobile-proof');
    await phone.getByTestId('mobile-tab-inbox').tap();
    await expect(notice.getByTestId('proof').first(), 'the notice never reached the phone').toBeVisible({ timeout: 60_000 });
    const held = notice.getByTestId('proof').and(phone.locator(`[data-item="${item.id}"]`)).first();
    await held.getByTestId('proof-open-presentation').tap();
    await expect(phone.locator('iframe').contentFrame().getByText('Before', { exact: true })).toBeVisible({ timeout: 30_000 });
    await shot(phone, 'phone-presentation');
    // A page takes the whole phone; Back leaves it.
    await phone.getByTestId('page-full').tap();
    await expect(held.getByTestId('proof-open-presentation')).toHaveText('Open');
    expect(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'the phone scrolls sideways').toBe(true);
    await held.getByTestId('proof-accept').tap();
    await expect(proof, 'what the phone accepted is accepted in the window').toHaveAttribute('data-stage', 'accepted', { timeout: 30_000 });
    await say(window, 'The presentation came, and it was accepted on the phone.', 6);

    // The detail can lie over the page.
    await window.getByTestId('plan-detail').getByRole('button', { name: 'Close the detail' }).click();
    await frame.locator('[data-tab="time"]').click();
    const sums = frame.getByTestId('project-summaries');
    await sums.getByTestId('summary-write').first().click();
    await expect(sums.getByTestId('proof-draft')).toHaveAttribute('data-stage', 'unwritten', { timeout: 60_000 });
    await say(window, 'You can have a project’s finished work summed up. No writing program runs here, so it says “Unwritten”.', 7);
    await shot(window, 'summary');
  } catch (error) {
    // First: what fails in the clean-up would hide it.
    console.log(`[proof] ${error instanceof Error ? error.stack : error}`);
    console.log(`[proof] window:\n${(await window.getByTestId('plan-frame').innerText({ timeout: 5_000 }).catch(() => 'no Projects page')).slice(-3000)}`);
    if (phone) console.log(`[proof] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
    throw error;
  } finally {
    await phone?.context().close();
    if (window !== localPage) await window.context().close();
    await ask(localPage, 'backlog:remove', { id: item.id }).catch(() => {});
  }
});
