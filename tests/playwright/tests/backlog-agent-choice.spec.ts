// e2e: linux
/**
 * Which agent, model and effort a piece of work starts on, over a real daemon: chosen for one item in the Add form, and for a
 * tracker's tasks by their tags. The host names the models; what it kept is read back from it, not from the page.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { runLeader } from '../fixtures/leader';

async function request(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<any> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as any;
    return rpc.request(method, payload, { timeoutMs: 30_000 });
  }, { method, payload });
}

/** The project's page, under the key the window knows it by: a folder without a remote is told apart by its computer. */
const openProject = (page: Page, key: string) => page.evaluate(async (key) => {
  const { planView } = (await import('/src/lib/stores/plan-view.svelte.ts' as string)) as any;
  const { backlogStore } = (await import('/src/lib/stores/backlog.svelte.ts' as string)) as any;
  const { windowKeyOf } = (await import('/src/lib/utils/rail-projects.ts' as string)) as any;
  planView.open('project', { projectKey: windowKeyOf(key, backlogStore.hosts[0].hostKey), section: 'project-backlog' });
}, key);

test('an item and a tracker\'s tags choose the model an agent starts on', async ({ page }) => {
  test.setTimeout(240_000);
  const run = Math.random().toString(36).slice(2, 8);
  const name = `orchard-${run}`;
  // Not in a temp folder: the daemon would rightly leave it out of the picker.
  const home = fs.mkdtempSync(path.join(os.homedir(), 'bt-e2e-models-'));
  let paused = false;
  let sourceId: string | undefined;
  try {
    await closeAllSessions();
    await page.setViewportSize({ width: 1280, height: 800 });
    await waitForSession(page, '/?auto-session');
    const repo = path.join(home, name);
    execFileSync('git', ['init', '-q', repo]);
    await request(page, 'project:identify', { paths: [repo] });
    let key = '';
    await expect.poll(async () => (key = (await request(page, 'project:list')).projects.find((p: any) => p.name === name)?.key ?? '')).not.toBe('');
    await request(page, 'backlog:pause');
    paused = true;

    const form = page.getByTestId('add-work');
    await textarea(page).focus();
    await runLeader(page, 'backlog', 'backlog:add');
    await expect(form).toBeVisible({ timeout: 20_000 });
    await form.getByTestId('project-picker-button').click();
    await form.getByTestId('project-picker-filter').fill(name);
    await page.keyboard.press('Enter');
    await form.getByTestId('add-work-agent').selectOption('agy');
    await expect(form.getByTestId('add-work-model').locator('option', { hasText: 'argon' })).toHaveCount(0);
    await form.getByTestId('add-work-model').selectOption('gemini-helium-high');
    await expect(form.getByTestId('add-work-effort')).toHaveCount(0);
    await form.getByTestId('add-work-prompt').fill(`Port the date helpers ${run}`);
    await form.getByTestId('add-work-submit').click();
    await expect(form).toHaveCount(0);
    const item = (await request(page, 'backlog:list')).items.find((i: any) => i.title.includes(run));
    expect(item).toMatchObject({ agent: 'agy', model: 'gemini-helium-high' });

    await openProject(page, key);
    const frame = page.getByTestId('plan-frame');
    await frame.locator(`[data-item="${item.id}"] [data-work-key]`).click();
    const detail = page.getByTestId('work-detail');
    await expect(detail.getByTestId('work-agent')).toHaveValue('agy');
    await expect(detail.getByTestId('work-model')).toHaveValue('gemini-helium-high');
    await page.keyboard.press('Escape');
    await openProject(page, key);

    // Everything on Claude, but what is tagged neon on that model; Antigravity asks nothing unless it is told to.
    await frame.getByTestId('work-source-add').click();
    const source = frame.getByTestId('work-source-form');
    await source.locator('input[type="text"]').first().fill(`e2e-${run}`);
    await source.getByTestId('source-model').selectOption('opus');
    await source.getByTestId('source-rule-add').click();
    await source.getByTestId('source-rule').locator('input').fill('neon');
    await source.getByTestId('rule-model').selectOption('gemini-4-neon-high');
    await expect(source.getByTestId('source-skip')).toBeChecked();
    await source.locator('button[type="submit"]').click();
    await expect(source).toHaveCount(0);
    const kept = async () => (await request(page, 'backlog:listSources')).sources.find((s: any) => s.settings.workspace === `e2e-${run}`);
    const added = await kept();
    sourceId = added.id;
    expect(added).toMatchObject({ agent: 'claude', model: 'opus', skipPermissions: true, rules: [{ tag: 'neon', agent: 'agy', model: 'gemini-4-neon-high' }] });
    await expect(frame.getByTestId('work-source-rules')).toContainText('Tagged neon: Antigravity, gemini-4-neon-high');

    // Changed later, without adding it again.
    await frame.getByTestId('work-source-change').click();
    await source.getByTestId('source-skip').uncheck();
    await source.getByTestId('source-effort').selectOption('high');
    await source.locator('button[type="submit"]').click();
    await expect(source).toHaveCount(0);
    expect(await kept()).toMatchObject({ id: sourceId, model: 'opus', effort: 'high', skipPermissions: false, rules: [{ tag: 'neon' }] });
  } finally {
    if (sourceId) await request(page, 'backlog:removeSource', { id: sourceId }).catch(() => {});
    const { items } = await request(page, 'backlog:list').catch(() => ({ items: [] }));
    for (const i of items.filter((x: any) => x.title.includes(run))) await request(page, 'backlog:remove', { id: i.id }).catch(() => {});
    if (paused) await request(page, 'backlog:resume').catch(() => {});
    fs.rmSync(home, { recursive: true, force: true });
  }
});
