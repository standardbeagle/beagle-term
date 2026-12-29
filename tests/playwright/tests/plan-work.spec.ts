// e2e: linux
/**
 * "Plan work" on a project's page, over a real daemon with stand-ins for the programs: a talk in a terminal, in /claude and in
 * /acp. Each opens in the project's folder, is told about the project, and shows the user that it was. The last choice is one press.
 *
 * And "Add work" with files: chosen, dropped and pasted, they are on the item, and its agent is told where they are.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { acpChat, acpChatHeader, acpChatMessages, chatMessages, claudeChat, closeAllSessions, readXtermContent, waitForSession } from '../fixtures';
import { countAttachments, installBackendSocketSeam, waitForLayoutPersisted } from '../fixtures/layout-signals';

const OUT = process.env.BEAGLE_E2E_UI_SWEEP_OUT;
const shot = async (page: Page, name: string) => { if (OUT) await page.screenshot({ path: `${OUT}/${name}.png` }); };

async function request(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<any> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as any;
    return rpc.request(method, payload, { timeoutMs: 30_000 });
  }, { method, payload });
}

const openProject = (page: Page, key: string) => page.evaluate(async (key) => {
  const { planView } = (await import('/src/lib/stores/plan-view.svelte.ts' as string)) as any;
  const { backlogStore } = (await import('/src/lib/stores/backlog.svelte.ts' as string)) as any;
  const { windowKeyOf } = (await import('/src/lib/utils/rail-projects.ts' as string)) as any;
  planView.open('project', { projectKey: windowKeyOf(key, backlogStore.hosts[0].hostKey) });
}, key);

let home = '';
let name = '';
let key = '';

test.beforeEach(async ({ page }) => {
  test.setTimeout(240_000);
  name = `orchard-${Math.random().toString(36).slice(2, 8)}`;
  // Not in a temp folder: the daemon would rightly leave it out of the projects.
  home = fs.mkdtempSync(path.join(os.homedir(), 'bt-e2e-talk-'));
  await closeAllSessions();
  await page.setViewportSize({ width: 1280, height: 800 });
  await installBackendSocketSeam(page);
  await waitForSession(page, '/?auto-session');
  const repo = path.join(home, name);
  execFileSync('git', ['init', '-q', repo]);
  await request(page, 'project:identify', { paths: [repo] });
  await expect.poll(async () => (key = (await request(page, 'project:list')).projects.find((p: any) => p.name === name)?.key ?? '')).not.toBe('');
});
test.afterEach(() => fs.rmSync(home, { recursive: true, force: true }));

/** Opens the project and starts a talk from the menu. */
async function plan(page: Page, way: 'chat' | 'terminal', agent: string, model?: string) {
  await openProject(page, key);
  await page.getByTestId('project-talk-menu').click({ timeout: 30_000 });
  const panel = page.getByTestId('project-talk-panel');
  await panel.getByTestId(`project-talk-${way}`).check({ timeout: 30_000 });
  await panel.getByTestId('project-talk-agent').selectOption(agent);
  if (model) await panel.getByTestId('project-talk-model').selectOption(model);
  await expect(panel).toContainText(`/${name} on `);
  await panel.getByTestId('project-talk-start').click();
  await expect(page.getByTestId('plan-frame')).toHaveCount(0, { timeout: 30_000 });
}

test('in a terminal: the program’s own command line, in the project’s folder, with the brief to read above it', async ({ page }) => {
  await plan(page, 'terminal', 'claude', 'opus');
  const brief = page.locator('.desktop-content:not(.hidden)').getByTestId('project-brief');
  await expect(brief.locator('summary')).toContainText('Told about the project, as of', { timeout: 60_000 });
  await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain('Mock Claude interactive');
  await shot(page, 'started-terminal');
  await brief.locator('summary').click();
  await expect(brief.locator('pre')).toContainText(`'${name}'`);
  await expect(brief.locator('pre')).toContainText('Add a task to the backlog or the tracker only after the user agreed');
  await shot(page, 'started-terminal-brief');
  await waitForLayoutPersisted(page, (desktops) => JSON.stringify(desktops).includes(`Plan work: ${name}`));
  await page.goto('/');
  await expect(brief.locator('summary')).toContainText('Told about the project, as of', { timeout: 60_000 });
});

test('in /claude: it asks first, shows what it was told, and still does after a reload', async ({ page }) => {
  await plan(page, 'chat', 'claude');
  await expect(chatMessages(page)).toContainText(`Echo: Plan work on ${name} with me.`, { timeout: 60_000 });
  // What it was told is not part of the talk.
  await expect(chatMessages(page)).not.toContainText('[Project brief');
  const brief = claudeChat(page).getByTestId('project-brief');
  await expect(brief.locator('summary')).toContainText('Told about the project, as of');
  await shot(page, 'started-chat-claude');
  await waitForLayoutPersisted(page, (desktops) => countAttachments(desktops, 'claude') > 0);
  await page.goto('/');
  await expect(claudeChat(page).getByTestId('project-brief').locator('summary')).toContainText('Told about the project, as of', { timeout: 60_000 });

  // The next one is one press.
  await openProject(page, key);
  await page.getByTestId('project-talk').and(page.locator('[title*="with Claude, in a chat"]')).click({ timeout: 30_000 });
  await expect(page.getByTestId('project-talk-panel')).toHaveCount(0);
  await expect(page.getByTestId('plan-frame')).toHaveCount(0, { timeout: 30_000 });
});

test('in /acp: the first message carries the brief, folded, and the next talk can choose the agent’s models', async ({ page }) => {
  await plan(page, 'chat', 'copilot');
  await expect(acpChatHeader(page)).toContainText(/copilot/i, { timeout: 60_000 });
  await expect(acpChatMessages(page)).toContainText(`Echo: Plan work on ${name} with me.`, { timeout: 60_000 });
  const brief = acpChat(page).locator('.message.user').getByTestId('project-brief');
  await expect(brief.locator('pre')).toBeHidden();
  await brief.locator('summary').click();
  await expect(brief.locator('pre')).toContainText(`'${name}'`);
  await shot(page, 'started-chat-acp');

  await plan(page, 'chat', 'copilot', 'mock/model-b');
  await expect(acpChat(page).filter({ visible: true })).toContainText('Mock Model B', { timeout: 60_000 });
});

/** A file as the browser gives it to the page, from a drag or the clipboard: neither can be scripted for real. */
async function giveFile(target: Locator, kind: 'drop' | 'paste', name: string, content: string) {
  await target.evaluate((el, { kind, name, content }) => {
    const data = new DataTransfer();
    data.items.add(new File([content], name, { type: name.endsWith('.png') ? 'image/png' : 'text/plain' }));
    if (kind === 'paste') return void el.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    for (const type of ['dragenter', 'dragover', 'drop']) el.dispatchEvent(new DragEvent(type, { dataTransfer: data, bubbles: true, cancelable: true }));
  }, { kind, name, content });
}

test('Add work takes files that are chosen, dropped and pasted, and the agent gets them', async ({ page }) => {
  const repo = path.join(home, name);
  execFileSync('git', ['-C', repo, '-c', 'user.name=e2e', '-c', 'user.email=e2e@example.invalid', 'commit', '-q', '--allow-empty', '-m', 'start']);
  await request(page, 'backlog:pause');
  let id = '';
  try {
    await page.evaluate(async (key) => {
      const { addWork } = (await import('/src/lib/stores/add-work.svelte.ts' as string)) as any;
      addWork.open({ project: key });
      addWork.choose({ hostKey: 'local', project: key });
    }, key);
    const form = page.getByTestId('add-work');
    await form.getByTestId('question-attach-input').setInputFiles({ name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('chosen') });
    await giveFile(form, 'drop', 'log.txt', 'dropped');
    await giveFile(form.getByTestId('add-work-prompt'), 'paste', 'shot.png', 'pasted');
    const complete = form.locator('[data-testid="chat-attachment"][data-state="complete"]');
    await expect(complete).toHaveCount(3, { timeout: 30_000 });

    // Unassigned keeps them on this computer, and closing the form keeps them on the form.
    await page.keyboard.press('Escape');
    await expect(form).toHaveCount(0);
    await page.evaluate(async () => ((await import('/src/lib/stores/add-work.svelte.ts' as string)) as any).addWork.open());
    await expect(complete).toHaveCount(3);
    await shot(page, 'add-work-files');
    await form.getByTestId('add-work-agent').selectOption('claude');
    await form.getByTestId('add-work-submit').click();
    await expect(form).toHaveCount(0, { timeout: 30_000 });

    const item = (await request(page, 'backlog:list')).items.find((i: any) => i.project === key);
    id = item.id;
    expect(item.files.map((f: any) => f.name)).toEqual(['notes.txt', 'log.txt', 'shot.png']);
    expect(item.files.map((f: any) => fs.readFileSync(f.path, 'utf8'))).toEqual(['chosen', 'dropped', 'pasted']);

    await openProject(page, key);
    await page.getByTestId('plan-frame').locator(`[data-item="${id}"] [data-work-key]`).click({ timeout: 30_000 });
    await expect(page.getByTestId('work-files')).toContainText('shot.png');
    await shot(page, 'work-detail-files');

    await request(page, 'backlog:resume');
    // What it waits for, so that a failure says why the agent did not start.
    const start = async () => {
      const now = (await request(page, 'backlog:list')).items.find((i: any) => i.id === id);
      return now.processId ? 'started' : `${now.state}: ${now.waitingText ?? now.reason ?? ''}`;
    };
    await expect.poll(start, { timeout: 60_000 }).toBe('started');
    // A new terminal is given 10 s to be recorded before the window can place it: until then the button says it is on no desktop.
    const terminal = page.getByTestId('work-detail').getByRole('button', { name: 'Terminal' });
    await expect(async () => {
      if (await terminal.isVisible()) await terminal.click({ timeout: 2_000 });
      await expect.poll(() => readXtermContent(page), { timeout: 3_000 }).toContain('Got file: - /');
    }).toPass({ timeout: 60_000 });
    // Long paths wrap.
    const told = (await readXtermContent(page)).replace(/\n/g, '');
    for (const f of item.files) expect(told).toContain(`Got file: - ${f.path}`);
  } finally {
    await request(page, 'backlog:resume').catch(() => {});
    if (id) await request(page, 'backlog:remove', { id }).catch(() => {});
  }
});
