// e2e: linux
/**
 * A goal against the real session server: set in the window, put on a piece of work, and still there after a reload, on All
 * projects as well as in what `plan:overview` answers. Then it is deleted, and the piece is under none.
 */
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, resetAppState } from '../fixtures/index';

const frame = (page: Page) => page.getByTestId('plan-frame');

test.afterEach(async ({ localPage }) => {
  const close = frame(localPage).getByRole('button', { name: 'Close', exact: true });
  if (await close.isVisible()) await close.click();
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** A terminal in `cwd` that stays, so its branch is a piece of work. */
const spawnIn = (page: Page, cwd: string) => page.evaluate(async (cwd) => {
  const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
    desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
  };
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request: (t: string, p: unknown, o: unknown) => Promise<unknown> };
  const sessionManagerId = desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
  if (!sessionManagerId) throw new Error('no session manager on the active desktop');
  await request('process:spawn', { sessionManagerId, command: 'pwsh', args: ['-NoLogo', '-NoProfile'], cwd, cols: 100, rows: 30, usePty: true },
    { resultTypes: ['process:spawned'], timeoutMs: 30_000 });
}, cwd);

/** The goal that the host names on a branch's piece, as the page is told it. */
const goalOnHost = (page: Page, branch: string) => page.evaluate(async (id) => {
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as {
    request: (t: string, p: unknown, o: unknown) => Promise<{ hosts: Array<{ result?: { projects: Array<{ pieces: Array<{ id: string; goal?: { title: string; dueOn?: string } }> }> } }> }>;
  };
  const answer = await request('plan:overview', {}, { timeoutMs: 30_000 });
  const goal = answer.hosts.flatMap((h) => h.result?.projects ?? []).flatMap((p) => p.pieces).find((p) => p.id === id)?.goal;
  return goal ? `${goal.title}, ${goal.dueOn ?? 'no day'}` : null;
}, `branch:${branch}`);

async function openAllProjects(page: Page) {
  await page.getByRole('tab', { name: /^Projects/ }).click();
  await page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }).click();
  await expect(frame(page)).toBeVisible({ timeout: 30_000 });
}

test('a goal set in the window is kept by the host, with its piece of work', async ({ localPage: page, tempDir }) => {
  test.setTimeout(240_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const [branch, title] = [`feat/goal-${token}`, `Release ${token}`];
  const repo = tempDir.file(`bt-goal-${token}`);
  const git = (...args: string[]) => execFileSync('git', ['-C', repo, '-c', 'user.name=Mira', '-c', 'user.email=mira@example.com', ...args]);
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);
  git('commit', '-q', '--allow-empty', '-m', 'Start');
  git('checkout', '-q', '-b', branch);
  git('commit', '-q', '--allow-empty', '-m', 'Work');
  await spawnIn(page, repo);

  await openAllProjects(page);
  const project = frame(page).getByTestId('plan-project').filter({ hasText: `bt-goal-${token}` });
  // The host notes a terminal's folder a moment after it started; "Read again" is the page's own way to look once more.
  await expect(async () => {
    if ((await project.count()) === 0) await frame(page).getByRole('button', { name: 'Read again' }).first().click();
    await expect(project.getByTestId('plan-piece').first()).toBeVisible({ timeout: 4_000 });
  }).toPass({ timeout: 90_000 });

  const detail = page.getByTestId('plan-detail');
  await project.getByTestId('plan-piece').first().click();
  await detail.getByTestId('piece-goal-change').click();
  await detail.getByTestId('goal-new').click();
  await detail.getByTestId('goal-name').fill(title);
  await detail.getByTestId('goal-day').fill('2031-05-06');
  await detail.getByTestId('goal-save').click();
  await expect(detail.getByTestId('piece-goal-name')).toHaveText(title, { timeout: 15_000 });
  await expect.poll(() => goalOnHost(page, branch), { timeout: 30_000 }).toBe(`${title}, 2031-05-06`);

  await page.reload();
  await openAllProjects(page);
  await frame(page).getByRole('button', { name: 'By goal', exact: true }).click();
  const group = frame(page).getByTestId('goal-group').filter({ hasText: title });
  await expect(group.getByTestId('plan-piece')).toHaveCount(1, { timeout: 60_000 });
  expect(await goalOnHost(page, branch)).toBe(`${title}, 2031-05-06`);

  await group.getByTestId('goal-head').getByRole('button').click();
  await detail.getByTestId('goal-delete').click();
  await expect(group).toHaveCount(0);
  await expect.poll(() => goalOnHost(page, branch), { timeout: 30_000 }).toBeNull();
  await frame(page).getByRole('button', { name: 'By project', exact: true }).click();
});
