// e2e: linux
/**
 * The Add form's project picker over a real daemon whose registry holds junk: temp folders and folders that are gone are not
 * offered, typing finds a project, and the form opens as the user last chose, also after a reload and in a second window.
 * The phone's project list leaves the same ones out.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { devices, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeAllSessions, textarea, waitForSession } from '../fixtures';
import { runLeader } from '../fixtures/leader';

async function request(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<any> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as any;
    return rpc.request(method, payload, { timeoutMs: 30_000 });
  }, { method, payload });
}

const T = (page: Page, id: string) => page.getByTestId('add-work').getByTestId(id);

async function openForm(page: Page) {
  await textarea(page).focus();
  await runLeader(page, 'backlog', 'backlog:add');
  await expect(T(page, 'add-work-prompt')).toBeVisible({ timeout: 20_000 });
}

/** The project and the priority are kept; host and agent are open again. */
async function expectChosen(page: Page, project: string, priority: string) {
  await expect(T(page, 'project-picker-button')).toContainText(project);
  await expect(T(page, 'add-work-agent')).toHaveValue('');
  await expect(T(page, 'add-work-priority')).toHaveValue(priority);
}

test('the picker offers real projects and the form opens as last chosen', async ({ page, tempDir, context, browser, baseURL }) => {
  // The daemon looks at the folders at most once a minute.
  test.setTimeout(240_000);
  const run = Math.random().toString(36).slice(2, 8);
  // Not in a temp folder: the daemon would rightly leave it out.
  const home = fs.mkdtempSync(path.join(os.homedir(), 'bt-e2e-projects-'));
  let paused = false;
  try {
    await closeAllSessions();
    await page.setViewportSize({ width: 1280, height: 800 });
    await waitForSession(page, '/?auto-session');
    const make = (dir: string) => { execFileSync('git', ['init', '-q', dir]); return dir; };
    const real = ['atlas', 'harbor', 'meadow'].map((n) => make(path.join(home, `${n}-${run}`)));
    const gone = Array.from({ length: 12 }, (_, i) => make(path.join(home, `gone-${run}-${i}`)));
    const temp = Array.from({ length: 12 }, (_, i) => make(tempDir.file(`temp-${run}-${i}`)));
    await request(page, 'project:identify', { paths: [...real, ...gone] });
    // Something the user did there puts a temp folder in the registry; visiting it does not.
    for (const p of temp) {
      await request(page, 'project:pin', { path: p, pinned: true });
      await request(page, 'project:pin', { path: p, pinned: false });
    }
    for (const p of gone) fs.rmSync(p, { recursive: true, force: true });
    await expect.poll(async () => {
      const { projects } = await request(page, 'project:list');
      return projects.filter((p: any) => p.name.includes(run) && p.offered).map((p: any) => p.name).sort();
    }, { timeout: 100_000, intervals: [5_000] }).toEqual(real.map((p) => path.basename(p)).sort());

    const { defaultBrowserType: _, ...iphone } = devices['iPhone 13'];
    const phoneContext = await browser.newContext({ ...iphone, baseURL });
    try {
      const phone = await phoneContext.newPage();
      await phone.goto('/m/');
      await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
      await phone.getByTestId('mobile-tab-terminals').tap();
      await phone.getByTestId('mobile-terminals-by-project').tap();
      await expect(phone.getByTestId('mobile-project').filter({ hasText: run })).toHaveCount(3, { timeout: 30_000 });
      await phone.screenshot({ path: 'test-results/pr-shots/after-phone.png', animations: 'disabled' });
    } finally {
      await phoneContext.close();
    }

    await request(page, 'backlog:pause');
    paused = true;
    await openForm(page);
    await T(page, 'project-picker-button').click();
    const ours = T(page, 'project-picker-option').filter({ hasText: run });
    await expect(ours).toHaveCount(3);
    await page.screenshot({ path: 'test-results/pr-shots/after-form.png', animations: 'disabled' });
    await T(page, 'project-picker-filter').fill(`meadow-${run}`);
    await expect(T(page, 'project-picker-option')).toHaveCount(1);
    await page.screenshot({ path: 'test-results/pr-shots/after-form-typed.png', animations: 'disabled' });
    await page.keyboard.press('Enter');
    await expect(T(page, 'project-picker-button')).toContainText(`meadow-${run}`);

    // What the daemon does not offer is still found by typing.
    await T(page, 'project-picker-button').click();
    await T(page, 'project-picker-filter').fill(`temp-${run}-1`);
    await expect(T(page, 'project-picker-option').first()).toContainText(`temp-${run}-1`);
    await page.keyboard.press('Escape');
    await expect(page.getByTestId('add-work')).toBeVisible();

    await T(page, 'add-work-agent').selectOption('agy');
    await T(page, 'add-work-priority').selectOption('high');
    await T(page, 'add-work-prompt').fill(`Picker item ${run}`);
    await T(page, 'add-work-submit').click();
    await expect(page.getByTestId('add-work')).toHaveCount(0);

    await openForm(page);
    await expectChosen(page, `meadow-${run}`, 'high');
    await page.reload();
    await expect(textarea(page)).toBeVisible({ timeout: 60_000 });
    await openForm(page);
    await expectChosen(page, `meadow-${run}`, 'high');
    const second = await context.newPage();
    await second.goto('/');
    await expect(textarea(second)).toBeVisible({ timeout: 60_000 });
    await openForm(second);
    await expectChosen(second, `meadow-${run}`, 'high');
    await second.close();
  } finally {
    const { items } = await request(page, 'backlog:list').catch(() => ({ items: [] }));
    for (const i of items.filter((x: any) => x.title.includes(run))) await request(page, 'backlog:remove', { id: i.id }).catch(() => {});
    if (paused) await request(page, 'backlog:resume').catch(() => {});
    fs.rmSync(home, { recursive: true, force: true });
  }
});
