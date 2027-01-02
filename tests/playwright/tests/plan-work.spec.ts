// e2e: linux
/**
 * "Plan work" on a project's page, over a real daemon with stand-ins for the programs: a talk in a terminal, in /claude and in
 * /acp. Each opens in the project's folder, is told about the project, and shows the user that it was. The last choice is one press.
 *
 * And "Add work" with files: chosen, dropped and pasted, they are on the item, and its agent is told where they are.
 *
 * And what a plan asks: one question answered in the panel, one on the phone, one opened from the project's page. BEAGLE_E2E_FILM
 * names a folder for a film of each.
 *
 * And work that waits is changed on the project's page: its priority, its place, its title. Who asked to be told gets one notice when it is planned.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { devices, type Browser, type Locator, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { acpChat, acpChatHeader, acpChatMessages, chatMessages, claudeChat, closeAllSessions, readXtermContent, textarea, waitForSession } from '../fixtures';
import { buildBctl } from '../fixtures/bctl';
import { clearQuestions, showQuestion } from '../fixtures/questions';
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
  planView.open('project', { projectKey: windowKeyOf(key, backlogStore.hosts[0].hostKey), section: 'project-backlog' });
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
// The last test's terminal too: left in front, the next spec's page opens on it, with no command line to type in.
test.afterAll(async () => { await closeAllSessions(); });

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
    // Pressed once, as soon as it is offered: the window learns where the terminal is by itself.
    await page.getByTestId('work-detail').getByRole('button', { name: 'Terminal' }).click({ timeout: 30_000 });
    await expect.poll(() => readXtermContent(page), { timeout: 30_000 }).toContain('Got file: - /');
    // Long paths wrap.
    const told = (await readXtermContent(page)).replace(/\n/g, '');
    for (const f of item.files) expect(told).toContain(`Got file: - ${f.path}`);
  } finally {
    await request(page, 'backlog:resume').catch(() => {});
    if (id) await request(page, 'backlog:remove', { id }).catch(() => {});
  }
});

const FILM = process.env.BEAGLE_E2E_FILM;
/** In a film a person must be able to read what is there before it goes on. */
const look = (page: Page) => (FILM ? page.waitForTimeout(1_800) : Promise.resolve());
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const itemOf = async (page: Page, title: string) => (await request(page, 'backlog:list')).items.find((i: any) => i.project === key && i.title === title);
const answersOf = async (page: Page, title: string) => (await itemOf(page, title))?.planning?.answers?.map((a: any) => a.answer) ?? [];

/** Runs a PowerShell script in a terminal of its own. */
async function inTile(page: Page, script: string) {
  await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
  await textarea(page).press('Enter');
}

/** The desktop in front. Its terminal may be, and then there is no command bar. */
const desktop = (p: Page) => p.locator('.desktop-content:not(.hidden)');

/** A page of its own, filmed when a film is asked for. */
async function filmed(browser: Browser, baseURL: string | undefined, film: string, phone: boolean, run: (p: Page) => Promise<void>) {
  const { defaultBrowserType: _, ...iphone } = devices['iPhone 13'];
  const size = phone ? iphone.viewport : { width: 1280, height: 800 };
  const context = await browser.newContext({ ...(phone ? iphone : { viewport: size }), baseURL, ...(FILM ? { recordVideo: { dir: FILM, size } } : {}) });
  const p = await context.newPage();
  try { await run(p); } finally {
    const video = p.video();
    await context.close();
    if (FILM) await video?.saveAs(path.join(FILM, `${film}.webm`));
  }
}

test('work that waits is changed on its project’s page, and who asked to be told hears once that it is planned', async ({ page }) => {
  const settings = path.join(process.env.BEAGLE_DATA_DIR?.trim() || path.join(os.homedir(), '.config', 'beagleterm'), 'instances', (process.env.BEAGLE_E2E_INSTANCE?.trim() || 'e2e').toLowerCase(), 'backlog.kdl');
  const before = fs.existsSync(settings) ? fs.readFileSync(settings, 'utf8') : null;
  const repo = path.join(home, name);
  execFileSync('git', ['-C', repo, '-c', 'user.name=e2e', '-c', 'user.email=e2e@example.invalid', 'commit', '-q', '--allow-empty', '-m', 'start']);
  const commit = execFileSync('git', ['-C', repo, 'rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
  const bc = `& ${psQuote(buildBctl())} backlog`;
  const ids: string[] = [];
  const mine = async () => (await request(page, 'backlog:list')).items.filter((i: any) => ids.includes(i.id));
  fs.writeFileSync(settings, 'plans "on"\n');
  await request(page, 'backlog:pause');
  try {
    // Nothing is planned by itself here: only what the test does changes an item.
    // The terminal stays in front of the command bar, so the same script sends the plan once the test has written it.
    const file = path.join(home, 'three.json');
    await inTile(page, `Set-Location ${psQuote(repo)}; ${bc} plans --off; while (-not (Test-Path ${psQuote(file)})) { Start-Sleep -Milliseconds 200 }; ${bc} set-plan (Get-Content ${psQuote(`${file}.id`)}) --file ${psQuote(file)}`);
    await expect.poll(async () => (await request(page, 'backlog:list')).plans?.onItsOwn, { timeout: 60_000 }).toBe(false);
    for (const title of ['One', 'Two', 'Three']) {
      const { item } = await request(page, 'backlog:add', { project: key, title: `${title} of ${name}`, prompt: `Do ${title}`, agent: 'claude', notifyOnPlan: title === 'Three' });
      ids.push(item.id);
    }
    await openProject(page, key);
    const rows = page.getByTestId('work-entered').locator('[data-testid="work-row"]');
    const order = async () => (await rows.allInnerTexts()).map((t) => /(One|Two|Three) of/.exec(t)?.[1]);
    const row = (title: string) => rows.filter({ hasText: `${title} of ${name}` });
    await expect.poll(order, { timeout: 30_000 }).toEqual(['One', 'Two', 'Three']);

    await row('One').getByTestId('work-down').click();
    await expect.poll(order).toEqual(['Two', 'One', 'Three']);
    await row('Three').getByTestId('row-priority').selectOption('high');
    await expect.poll(order).toEqual(['Three', 'Two', 'One']);
    await shot(page, 'project-work-waiting');

    // Dragged above one of another priority, it takes that priority.
    // The rows slide to their new places first: measured on the way, the drop would land between two others.
    await expect.poll(() => page.getByTestId('work-entered').evaluate((el) => el.getAnimations({ subtree: true }).filter((x) => x.playState === 'running' && x.effect?.getTiming().iterations !== Infinity).length)).toBe(0);
    const from = (await page.getByTestId('work-entered').getByTestId('work-drag').nth(2).boundingBox())!;
    const to = (await row('Three').boundingBox())!;
    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(from.x + from.width / 2, to.y + to.height / 2, { steps: 12 });
    await page.mouse.move(from.x + from.width / 2, to.y + 2, { steps: 4 });
    await page.mouse.up();
    await expect.poll(order).toEqual(['One', 'Three', 'Two']);
    expect((await mine()).find((i: any) => i.id === ids[0]).priority).toBe('high');

    await row('Two').getByTestId('row-edit').click();
    await page.getByTestId('work-edit-title').fill(`Two of ${name}, renamed`);
    await shot(page, 'work-edit');
    await page.getByTestId('work-edit-save').click();
    await expect(page.getByTestId('work-edit-form')).toHaveCount(0);
    await expect(row('Two')).toContainText('renamed');
    expect((await mine()).find((i: any) => i.id === ids[1])).toMatchObject({ title: `Two of ${name}, renamed`, prompt: 'Do Two' });

    // The choice is there exactly where the host has an agent that plans.
    const { plans } = await request(page, 'backlog:list');
    expect(plans.tellsWhenPlanned).toBe(true);
    await page.evaluate(async (key) => ((await import('/src/lib/stores/add-work.svelte.ts' as string)) as any).addWork.open({ hostKey: 'local', project: key }), key);
    await expect(page.getByTestId('add-work-plan-now')).toHaveCount(plans.writer ? 1 : 0);
    if (plans.writer) await expect(page.getByTestId('add-work-plan-now')).not.toBeChecked();
    await shot(page, 'add-work-plan-now');
    await page.keyboard.press('Escape');
    await page.evaluate(async () => ((await import('/src/lib/stores/plan-view.svelte.ts' as string)) as any).planView.close());

    // A plan from outside ends its planning too.
    fs.writeFileSync(`${file}.id`, ids[2]);
    fs.writeFileSync(`${file}.new`, JSON.stringify({ commit, summary: 'Three, in one small file.', touches: ['src/three.ts'], testedBy: 'npm test' }));
    fs.renameSync(`${file}.new`, file);
    const told = () => page.evaluate(async (title) => {
      const { posts } = (await import('/src/lib/stores/posts.svelte.ts' as string)) as any;
      return posts.inInbox.filter((p: any) => p.title?.includes(title)).map((p: any) => p.title);
    }, `Three of ${name}`);
    await expect.poll(told, { timeout: 60_000 }).toEqual([`Planned: Three of ${name}`]);
    expect((await mine()).find((i: any) => i.id === ids[2]).notifyOnPlan ?? null).toBeNull();
  } finally {
    for (const id of ids) await request(page, 'backlog:remove', { id }).catch(() => {});
    await request(page, 'backlog:resume').catch(() => {});
    if (before === null) fs.rmSync(settings, { force: true });
    else fs.writeFileSync(settings, before);
  }
});

test('what a plan asks is a question like any other: answered in the panel, on the phone, and from the project’s page', async ({ page, browser, baseURL }) => {
  // The daemon reads its settings again when the file changes (BacklogSettings).
  const settings = path.join(process.env.BEAGLE_DATA_DIR?.trim() || path.join(os.homedir(), '.config', 'beagleterm'), 'instances', (process.env.BEAGLE_E2E_INSTANCE?.trim() || 'e2e').toLowerCase(), 'backlog.kdl');
  const before = fs.existsSync(settings) ? fs.readFileSync(settings, 'utf8') : null;
  const repo = path.join(home, name);
  execFileSync('git', ['-C', repo, '-c', 'user.name=e2e', '-c', 'user.email=e2e@example.invalid', 'commit', '-q', '--allow-empty', '-m', 'start']);
  const commit = execFileSync('git', ['-C', repo, 'rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
  const store = { question: `Which store keeps the orders of ${name}?`, options: [{ label: 'SQLite', detail: 'one file, nothing to run' }, { label: 'Postgres' }], recommended: 'SQLite', why: 'The rest of the app uses it already' };
  const work = [
    { title: 'Keep the orders', file: 'orders', question: store },
    { title: 'Send the weekly mail', file: 'mail', question: { ...store, question: `When does the mail of ${name} go out?`, options: [{ label: 'Monday morning' }, { label: 'Friday noon' }], recommended: 'Monday morning', why: 'People plan their week then' } },
    { title: 'Name the export', file: 'export', question: `What is the export of ${name} called?` }
  ];
  fs.writeFileSync(settings, 'plans "on"\n');
  await clearQuestions(page);
  try {
    const bc = `& ${psQuote(buildBctl())} backlog`;
    const script = [`Set-Location ${psQuote(repo)}`, `${bc} plans --off`, ...work.flatMap((w) => {
      const file = path.join(home, `${w.file}.json`);
      fs.writeFileSync(file, JSON.stringify({ commit, summary: `${w.title}, in one small file.`, touches: [`src/${w.file}.ts`], testedBy: 'npm test', questions: [w.question] }));
      return [`$id = [regex]::Match((${bc} add --title ${psQuote(w.title)} -- ${psQuote(w.title)} | Out-String), 'bl_\\w+').Value`, `${bc} set-plan $id --file ${psQuote(file)}`];
    })].join('; ');
    // Held until each has its plan: with plans off, an item starts as soon as there is room, and one at work asks nothing.
    await request(page, 'backlog:pause');
    await inTile(page, script);
    for (const w of work) await expect.poll(async () => (await itemOf(page, w.title))?.planning?.asks, { timeout: 90_000 }).toBe(true);
    await request(page, 'backlog:resume');
    const [orders, mail, exported] = work.map((w) => w.title);

    await filmed(browser, baseURL, 'panel', false, async (p) => {
      await p.goto('/');
      const panel = p.getByTestId('notice-column');
      await expect(desktop(p)).toBeVisible({ timeout: 60_000 });
      await showQuestion(p, store.question);
      const card = panel.getByTestId('post-round');
      await expect(panel.getByTestId('post-asker')).not.toContainText('terminal');
      await expect(panel.getByText('For the plan of')).toHaveCount(1);
      await expect(card.getByTestId('post-round-why')).toHaveText(store.why);
      await look(p);
      await card.getByRole('radio', { name: /SQLite/ }).click();
      await shot(p, 'plan-question-panel');
      await look(p);
      await panel.getByTestId('post-round-send').click();
      await expect.poll(() => answersOf(page, orders), { timeout: 30_000 }).toEqual(['SQLite']);
      await look(p);
    });

    await filmed(browser, baseURL, 'phone', true, async (p) => {
      await p.goto('/m/?scopes=respond');
      const row = p.getByTestId('mobile-section-needs').getByTestId('mobile-row').filter({ hasText: 'When does the mail' });
      await expect(row).toBeVisible({ timeout: 60_000 });
      await look(p);
      await expect(row.getByTestId('mobile-card-context')).not.toContainText('Shell');
      const round = row.getByTestId('mobile-round');
      await expect(round).toBeVisible();
      await round.getByRole('radio', { name: /Friday noon/ }).tap();
      await shot(p, 'plan-question-phone');
      await look(p);
      await round.getByTestId('mobile-round-send').tap();
      await expect.poll(() => answersOf(page, mail), { timeout: 30_000 }).toEqual(['Friday noon']);
      await look(p);
    });

    await filmed(browser, baseURL, 'project', false, async (p) => {
      await p.goto('/');
      await expect(desktop(p)).toBeVisible({ timeout: 60_000 });
      // Closed is "not now": the item still asks, and its page still opens it.
      const panel = p.getByTestId('notice-column');
      if (await panel.isVisible()) await panel.getByTestId('notice-column-close').click();
      expect((await itemOf(page, exported)).planning.asks).toBe(true);
      await openProject(p, key);
      const row = p.getByTestId('plan-frame').locator('[data-testid="work-row"]').filter({ hasText: exported });
      await expect(row).toContainText('Question for you', { timeout: 30_000 });
      await look(p);
      await row.getByTestId('work-answer').click();
      await expect(p.getByTestId('plan-frame')).toHaveCount(0);
      await panel.getByTestId('post-round-text').fill('Harvest table');
      await shot(p, 'plan-question-project');
      await look(p);
      await panel.getByTestId('post-round-send').click();
      await expect.poll(() => answersOf(page, exported), { timeout: 30_000 }).toEqual(['Harvest table']);
      await look(p);
    });
    // Nobody is asked again.
    for (const w of work) expect((await itemOf(page, w.title)).planning.asks).toBe(false);
  } finally {
    await request(page, 'backlog:resume').catch(() => {});
    for (const w of work) {
      const i = await itemOf(page, w.title).catch(() => null);
      if (i) await request(page, 'backlog:remove', { id: i.id }).catch(() => {});
    }
    if (before === null) fs.rmSync(settings, { force: true });
    else fs.writeFileSync(settings, before);
  }
});
