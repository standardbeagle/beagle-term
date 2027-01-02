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

const ask = <T>(page: Page, type: string, payload: Record<string, unknown> = {}) => page.evaluate(async ({ type, payload }) => {
  const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as { request: (t: string, p: unknown, o: unknown) => Promise<unknown> };
  return request(type, payload, { timeoutMs: 30_000 });
}, { type, payload }) as Promise<T>;

type Overview = { hosts: Array<{ result?: { projects: Array<{ pieces: Array<{ id: string; goal?: { title: string; dueOn?: string } }> }> } }> };

/** The goal that the host names on a piece, as the page is told it. */
const goalOnHost = async (page: Page, piece: string) => {
  const answer = await ask<Overview>(page, 'plan:overview');
  const goal = answer.hosts.flatMap((h) => h.result?.projects ?? []).flatMap((p) => p.pieces).find((p) => p.id === piece)?.goal;
  return goal ? `${goal.title}, ${goal.dueOn ?? 'no day'}` : null;
};

async function openAllProjects(page: Page) {
  await page.getByRole('tab', { name: /^Projects/ }).click();
  await page.getByTestId('plan-nav').getByRole('button', { name: /All projects/ }).click();
  await expect(frame(page)).toBeVisible({ timeout: 30_000 });
}

test('a goal set in the window is kept by the host, with its piece of work', async ({ localPage: page, tempDir }) => {
  test.setTimeout(240_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const title = `Release ${token}`;
  const repo = tempDir.file(`bt-goal-${token}`);
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);
  // A plain shell is no work by itself. An item of the backlog is, and a paused backlog starts no agent for it.
  await ask(page, 'backlog:pause');
  try {
    const { item } = await ask<{ item: { id: string } }>(page, 'backlog:add', { cwd: repo, agent: 'agy', prompt: `Goal piece ${token}` });
    try {
      await goalSetKeptAndDeleted(page, `bt-goal-${token}`, `item:${item.id}`, title);
    } finally {
      await ask(page, 'backlog:remove', { id: item.id });
    }
  } finally {
    await ask(page, 'backlog:resume');
  }
});

async function goalSetKeptAndDeleted(page: Page, projectName: string, piece: string, title: string) {
  await openAllProjects(page);
  await frame(page).getByRole('button', { name: 'Pieces', exact: true }).click();
  const project = frame(page).getByTestId('plan-project').filter({ hasText: projectName });
  await expect(project.getByTestId('plan-piece').first()).toBeVisible({ timeout: 60_000 });

  const detail = page.getByTestId('plan-detail');
  await project.getByTestId('plan-piece').first().click();
  await detail.getByTestId('piece-goal-change').click();
  await detail.getByTestId('goal-new').click();
  await detail.getByTestId('goal-name').fill(title);
  await detail.getByTestId('goal-day').fill('2031-05-06');
  await detail.getByTestId('goal-save').click();
  await expect(detail.getByTestId('piece-goal-name')).toHaveText(title, { timeout: 15_000 });
  await expect.poll(() => goalOnHost(page, piece), { timeout: 30_000 }).toBe(`${title}, 2031-05-06`);

  await page.reload();
  await openAllProjects(page);
  await frame(page).getByRole('button', { name: 'Goals', exact: true }).click();
  const group = frame(page).getByTestId('goal-group').filter({ hasText: title });
  await expect(group.getByTestId('plan-piece')).toHaveCount(1, { timeout: 60_000 });
  expect(await goalOnHost(page, piece)).toBe(`${title}, 2031-05-06`);

  await group.getByTestId('goal-head').getByRole('button').click();
  await detail.getByTestId('goal-delete').click();
  await expect(group).toHaveCount(0);
  await expect.poll(() => goalOnHost(page, piece), { timeout: 30_000 }).toBeNull();
  await frame(page).getByRole('button', { name: 'Pieces', exact: true }).click();
}
