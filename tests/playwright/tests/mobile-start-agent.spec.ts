// e2e: linux
/**
 * "Start agent" on the phone (docs/design/web-client/DESIGN.md, "Spawning from the phone"): from a project's sheet the
 * phone queues a claude or agy session on that project's host, through the host's backlog, and the sheet follows the
 * item the host answered with.
 *
 * The host's backlog is PAUSED for the test, so the queued item never starts a real agent CLI on the test machine: what
 * is under test is the phone's request reaching the backlog of the right project and the sheet showing what the host
 * said (the start itself — the backlog admitting an item into its own terminal — is the backlog's, and its own specs
 * and unit tests cover it). The phone is the mobile shell on the dev backend's `/ws`; `?scopes=agents` gives the page
 * the Start agents scope a paired device would be granted in Settings › Remote access (the dev server has no gate to
 * ask, and the web host's gate is covered by `AgentStartGateTests`).
 */

import { test, expect, devices, type Browser, type Page } from '@playwright/test';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const ACTIVE = '.desktop-content:not(.hidden)';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined, search = ''): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto(`/m/${search}`);
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** A backlog request from the desktop window, through its own request layer. */
async function backlog(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<{ ok: boolean; value?: unknown }> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<{ ok: boolean; value?: unknown }>;
    };
    const r = await rpc.tryRequest(method, payload, { timeoutMs: 30_000 });
    return { ok: r.ok, value: r.ok ? r.value : undefined };
  }, { method, payload });
}

test.describe('mobile Start agent', () => {
  test.setTimeout(240_000);

  test('the phone queues an agent in a project on its host, and the sheet shows the queued start', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    // A project of its own: a git checkout the session server records once a terminal runs in it.
    const repo = mkdtempSync(join(e2eTmpdir(), `beagle-start-agent-${token}-`));
    execFileSync('git', ['init', '-q', repo]);
    const script = join(repo, 'idle.js');
    writeFileSync(script, `console.log('idle-${token}'); setInterval(() => {}, 1 << 30);\n`);
    const projectName = repo.split(/[\\/]/).pop()!;

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    expect((await backlog(page, 'backlog:pause')).ok, 'could not pause the backlog').toBe(true);
    let itemId: string | null = null;
    const phone = await openPhone(browser, baseURL, '?scopes=agents');
    try {
      // Two commands: the cd sets the session's folder (the program's project), then the program runs as a terminal
      // of its own. One `cd …; node …` line runs in the shell and never comes back to its prompt.
      await runCommand(page, `cd '${repo.replace(/\\/g, '/')}'`);
      await runCommand(page, `node '${join(repo, 'idle.js').replace(/\\/g, '/')}'`);
      await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `idle-${token}` }).first()).toBeVisible({ timeout: 30_000 });

      await phone.getByTestId('mobile-refresh').tap();
      await phone.getByTestId('mobile-tab-terminals').tap();
      await phone.getByTestId('mobile-terminals-by-project').tap();
      const group = phone.getByTestId('mobile-project').filter({ hasText: projectName }).first();
      await expect(group, 'the project never reached the Terminals tab').toBeVisible({ timeout: 45_000 });
      await group.getByTestId('mobile-project-open').tap();

      const sheet = phone.getByTestId('mobile-project-screen');
      await expect(sheet).toBeVisible();
      await sheet.getByTestId('mobile-project-start-agent').tap();
      const form = sheet.getByTestId('mobile-start-agent-form');
      await expect(form).toBeVisible();
      await form.getByTestId('mobile-start-agent-agy').check();
      await form.getByTestId('mobile-start-agent-prompt').fill(`e2e task ${token}`);
      await form.getByTestId('mobile-start-agent-queue').tap();

      await expect(sheet.getByTestId('mobile-start-agent-message')).toContainText('Queued', { timeout: 30_000 });
      const row = sheet.getByTestId('mobile-backlog-item').filter({ hasText: `e2e task ${token}` });
      await expect(row).toBeVisible();
      await expect(row).toHaveAttribute('data-state', 'queued');
      await expect(row).toContainText('Antigravity');
      await phone.screenshot({ path: testInfo.outputPath('mobile-start-agent.png'), fullPage: true });

      // The host's backlog holds it, in this project, as the phone asked: agy, at the back of the queue.
      const listed = await backlog(page, 'backlog:list', {});
      const items = ((listed.value as { items?: Array<Record<string, unknown>> } | undefined)?.items ?? [])
        .filter((i) => i.prompt === `e2e task ${token}`);
      expect(items).toHaveLength(1);
      itemId = items[0].id as string;
      expect(items[0]).toMatchObject({ agent: 'agy', priority: 'normal', state: 'queued', projectName });
    } catch (error) {
      console.log(`[mobile start agent] phone:\n${(await phone.locator('body').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      if (itemId) await backlog(page, 'backlog:remove', { id: itemId }).catch(() => {});
      await backlog(page, 'backlog:resume').catch(() => {});
      await phone.context().close();
      await closeAllSessions();
    }
  });

  test('without the Start agents scope the sheet says how to turn it on', async ({ page, browser, baseURL }) => {
    const token = randomUUID().slice(0, 8);
    const repo = mkdtempSync(join(e2eTmpdir(), `beagle-start-agent-off-${token}-`));
    execFileSync('git', ['init', '-q', repo]);
    writeFileSync(join(repo, 'idle.js'), `console.log('idle-${token}'); setInterval(() => {}, 1 << 30);\n`);
    const projectName = repo.split(/[\\/]/).pop()!;

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const phone = await openPhone(browser, baseURL);
    try {
      // Two commands: the cd sets the session's folder (the program's project), then the program runs as a terminal
      // of its own. One `cd …; node …` line runs in the shell and never comes back to its prompt.
      await runCommand(page, `cd '${repo.replace(/\\/g, '/')}'`);
      await runCommand(page, `node '${join(repo, 'idle.js').replace(/\\/g, '/')}'`);
      await expect(page.locator(`${ACTIVE} .xterm`).filter({ hasText: `idle-${token}` }).first()).toBeVisible({ timeout: 30_000 });
      await phone.getByTestId('mobile-refresh').tap();
      await phone.getByTestId('mobile-tab-terminals').tap();
      await phone.getByTestId('mobile-terminals-by-project').tap();
      const group = phone.getByTestId('mobile-project').filter({ hasText: projectName }).first();
      await expect(group).toBeVisible({ timeout: 45_000 });
      await group.getByTestId('mobile-project-open').tap();
      const sheet = phone.getByTestId('mobile-project-screen');
      await sheet.getByTestId('mobile-project-start-agent').tap();
      await expect(sheet.getByTestId('mobile-start-agent-form')).toHaveCount(0);
      await expect(sheet.getByTestId('mobile-start-agent-message')).toContainText('Start agents');
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
