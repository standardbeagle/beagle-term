// e2e: linux and windows: runs bctl.exe there
/**
 * The inbox, the backlog, a project's details and the app menu, from the keyboard alone (docs/features/leader-key.md):
 * every step is Ctrl+' and the keys the menu shows, or a key the view itself takes. Nothing here clicks.
 * Real questions (bctl notice post), real backlog items and real git checkouts, with two desktops.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import { randomUUID } from 'node:crypto';
import { join, resolve } from 'node:path';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { addDesktop, closeAllSessions, desktopSidebar, focusXterm, isWindows, runCommand, selectSessionsLens, tabs, textarea, waitForSession, xtermContainer } from '../fixtures';
import { clearQuestions } from '../fixtures/questions';
import type { TestTempDir } from '../fixtures/temp';
import { LEADER, leaderMenu, runLeader, typeLeader } from '../fixtures/leader';

const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
const encoded = (script: string) => Buffer.from(script, 'utf16le').toString('base64');
const shot = (page: Page, name: string) => page.screenshot({ path: `test-results/pr-shots/keynav-${name}.png`, animations: 'disabled' });
const lens = (page: Page, id: string) => desktopSidebar(page).getByTestId(`${id}-lens`);
/** The backlog's lists are on the planning page Next days. */
const view = (page: Page, id: string) => (id === 'backlog' ? page.getByTestId('plan-frame') : lens(page, id));
const focusedIn = (of: Locator) => of.evaluate((el) => el.contains(document.activeElement));
const appMenu = (page: Page) => page.getByTestId('app-menu-list');

async function request(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<unknown> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
      request(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<unknown>;
    };
    return rpc.request(method, payload, { timeoutMs: 30_000 });
  }, { method, payload });
}

/** A program that takes the whole screen and records every byte it is sent; the keyboard is in it on return. */
async function fullScreenProgram(page: Page, dir: TestTempDir): Promise<() => string> {
  const log = dir.file('keys.log');
  const program = dir.file('full-screen.cjs');
  const recorder = resolve(process.cwd(), 'fixtures/mock-key-recorder.cjs');
  fs.writeFileSync(program, `process.stdout.write('\\x1b[?1049h\\x1b[2J\\x1b[H');\nrequire(${JSON.stringify(recorder)});\n`);
  const slashes = (p: string) => p.replace(/\\/g, '/');
  await textarea(page).fill(`/x node "${slashes(program)}" "${slashes(log)}"`);
  await textarea(page).press('Enter');
  await expect(xtermContainer(page)).toContainText('recorder-up', { timeout: 45_000 });
  await focusXterm(page);
  // Without the terminal's own reports (focus, cursor position), which are not typing.
  return () => fs.readFileSync(log, 'latin1').replace(/\x1b\[[0-9;?>]*[A-Za-z~]/g, '');
}

test.describe('the views, from the leader', () => {
  test.setTimeout(240_000);

  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await page.setViewportSize({ width: 1280, height: 800 });
    await waitForSession(page, '/?auto-session');
    // The planning pages load with the first one opened, and a view gives up on that after 5 s (view-nav.ts). The dev
    // server compiles them then, which took longer on a busy machine; the app has them built.
    await page.evaluate(() => import('/src/lib/components/plan/PlanHost.svelte' as string).then(() => {}));
    await textarea(page).focus();
  });
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  test('Space opens the app menu, and Esc goes back to the shell or to the full-screen program it was opened over', async ({ page, tempDir }) => {
    await page.keyboard.press(LEADER);
    await expect(leaderMenu(page)).toContainText('app menu', { timeout: 5_000 });
    await shot(page, 'menu');
    await page.keyboard.press('Space');
    await expect(leaderMenu(page)).toHaveCount(0);
    await expect(page.getByTestId('app-menu-settings')).toBeFocused();
    await page.keyboard.press('ArrowDown');
    await expect(page.getByTestId('app-menu-shortcuts')).toBeFocused();
    await shot(page, 'app-menu');
    await page.keyboard.press('Escape');
    await expect(appMenu(page)).toHaveCount(0);
    await expect(textarea(page)).toBeFocused();
    await expect(textarea(page)).toHaveValue('');

    const got = await fullScreenProgram(page, tempDir);
    await typeLeader(page, ['Space']);
    await expect(page.getByTestId('app-menu-settings')).toBeFocused();
    await shot(page, 'app-menu-over-program');
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('Escape');
    await expect(appMenu(page)).toHaveCount(0);
    await page.keyboard.press('z');
    await expect.poll(got, 'only the key typed after the menu reached the program').toBe('z');

    // Enter runs the item: the keyboard help, which lists the new keys.
    await typeLeader(page, ['Space']);
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Enter');
    await expect(page.getByText('Go to the item\'s terminal').first()).toBeVisible({ timeout: 10_000 });
    await expect(page.getByText('App menu').first()).toBeAttached();
    await page.keyboard.press('Escape');
    await focusXterm(page);
    await page.keyboard.press('Control+c');
  });

  test('empty lists say so, take the keyboard, and Esc gives it back to the program', async ({ page, tempDir }) => {
    await clearQuestions(page);
    const got = await fullScreenProgram(page, tempDir);
    for (const id of ['inbox', 'backlog']) {
      await runLeader(page, id, `${id}:open`);
      await expect(view(page, id)).toBeVisible();
      await expect.poll(() => focusedIn(view(page, id)), `${id} has the keyboard`).toBe(true);
      await runLeader(page, id, `${id}:next`);
      await page.keyboard.press('Escape');
      await expect.poll(() => focusedIn(xtermContainer(page)), `${id} gave the keyboard back`).toBe(true);
    }
    await page.keyboard.press('z');
    await expect.poll(got).toBe('z');
    await page.keyboard.press('Control+c');
  });

  test('inbox: open, move, the next question, its terminal on another desktop, answer', async ({ page, tempDir }) => {
    const token = randomUUID().slice(0, 6);
    const bc = tempDir.file(isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    await clearQuestions(page);
    // A terminal with a question on each of two desktops; the keyboard is on a third.
    const names = ['one', 'two'];
    for (const name of names) {
      const ask = `& ${psQuote(bc)} notice post --kind action --title ${psQuote(`Which store for ${name} ${token}?`)} --option ${psQuote('a=Alpha')} --option ${psQuote('b=Bravo')}`;
      await textarea(page).fill(`/tile pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${encoded(ask)}`);
      await textarea(page).press('Enter');
      await expect.poll(async () => JSON.stringify(await request(page, 'post:list')), { timeout: 60_000 }).toContain(`for ${name} ${token}`);
      await addDesktop(page);
    }
    const got = await fullScreenProgram(page, tempDir);

    await runLeader(page, 'inbox', 'inbox:open');
    const cards = lens(page, 'inbox').locator('[data-inbox-key]').filter({ hasText: token });
    await expect(cards).toHaveCount(2, { timeout: 30_000 });
    const selected = () => page.evaluate(() => (document.activeElement as HTMLElement | null)?.dataset.inboxKey ?? null);
    await expect.poll(selected).not.toBeNull();
    await shot(page, 'inbox');
    const first = await selected();
    await runLeader(page, 'inbox', 'inbox:next');
    await expect.poll(selected).not.toBe(first);
    await runLeader(page, 'inbox', 'inbox:prev');
    await expect.poll(selected).toBe(first);
    await runLeader(page, 'inbox', 'inbox:next-needing');
    await expect.poll(selected).not.toBeNull();

    // Esc: back in the program, on its own desktop. Nothing of the above reached it.
    await page.keyboard.press('Escape');
    await expect.poll(() => focusedIn(xtermContainer(page))).toBe(true);
    await page.keyboard.press('z');
    await expect.poll(got).toBe('z');

    await selectSessionsLens(page);
    await expect(tabs(page).nth(2)).toHaveClass(/active/);
    await focusXterm(page);
    await runLeader(page, 'inbox', 'inbox:open');
    await expect.poll(selected).not.toBeNull();
    const asked = await page.evaluate(() => (document.activeElement as HTMLElement).innerText);
    await runLeader(page, 'inbox', 'inbox:terminal');
    await selectSessionsLens(page);
    await expect(tabs(page).nth(names.findIndex((n) => asked.includes(`for ${n} `))), "the desktop of the question's terminal").toHaveClass(/active/, { timeout: 10_000 });

    await runLeader(page, 'inbox', 'inbox:open');
    await expect.poll(selected).not.toBeNull();
    await runLeader(page, 'inbox', 'inbox:answer');
    const panel = page.locator('[data-testid="notice-column"]');
    await expect(panel).toContainText(token, { timeout: 15_000 });
    await shot(page, 'inbox-answer');
    await clearQuestions(page);
  });

  test('backlog: open, move, reorder, pause, add and remove, and in a narrow window', async ({ page, tempDir }) => {
    const token = randomUUID().slice(0, 6);
    const repo = tempDir.file(`beagle-keynav-backlog-${token}`);
    execFileSync('git', ['init', '-q', repo]);
    await request(page, 'backlog:pause'); // nothing may start an agent here
    try {
      for (const n of ['one', 'two', 'three']) {
        await request(page, 'backlog:add', { cwd: repo, agent: 'claude', prompt: `${n} ${token}`, title: `${n} ${token}` });
      }
      const got = await fullScreenProgram(page, tempDir);
      const items = view(page, 'backlog').getByTestId('work-row').filter({ hasText: token });
      const order = async () => (await items.allInnerTexts()).map((t) => /(one|two|three) /.exec(t)?.[1]);
      const selected = () => page.evaluate((t) => new RegExp(`(one|two|three) ${t}`).exec((document.activeElement as HTMLElement)?.innerText ?? '')?.[1] ?? null, token);

      await runLeader(page, 'backlog', 'backlog:open');
      await expect(items).toHaveCount(3, { timeout: 30_000 });
      await expect.poll(selected).toBe('one');
      await shot(page, 'backlog');
      await runLeader(page, 'backlog', 'backlog:next');
      await expect.poll(selected).toBe('two');
      await runLeader(page, 'backlog', 'backlog:up');
      await expect.poll(order).toEqual(['two', 'one', 'three']);
      await expect.poll(selected, 'the moved item is still selected').toBe('two');
      await runLeader(page, 'backlog', 'backlog:down');
      await expect.poll(order).toEqual(['one', 'two', 'three']);

      const paused = view(page, 'backlog').getByTestId('line-paused');
      const project = repo.split(/[\\/]/).pop()!;
      await expect(paused.filter({ hasText: project })).toHaveCount(0);
      await runLeader(page, 'backlog', 'backlog:pause-project');
      await expect(paused.filter({ hasText: project })).toHaveCount(1);

      // Remove asks first: No keeps it, Yes removes it, and the keyboard moves to a neighbour.
      page.once('dialog', (d) => void d.dismiss());
      await runLeader(page, 'backlog', 'backlog:remove');
      await expect(items).toHaveCount(3);
      page.once('dialog', (d) => void d.accept());
      await runLeader(page, 'backlog', 'backlog:remove');
      await expect.poll(order).toEqual(['one', 'three']);
      await expect.poll(selected).not.toBeNull();

      await runLeader(page, 'backlog', 'backlog:add');
      await expect(page.getByTestId('add-work-prompt')).toBeFocused();
      await page.keyboard.type("it's typed here");
      await expect(page.getByTestId('add-work-prompt')).toHaveValue("it's typed here");
      await page.keyboard.press('Escape');
      await expect(page.getByTestId('add-work')).toHaveCount(0);

      // The page has the desktop's place: Esc closes it, and the program has the keyboard. In a narrow window too.
      await page.keyboard.press('Escape');
      await expect(view(page, 'backlog')).toHaveCount(0);
      await expect.poll(() => focusedIn(xtermContainer(page))).toBe(true);
      await page.setViewportSize({ width: 640, height: 720 });
      await runLeader(page, 'backlog', 'backlog:open');
      await expect.poll(selected).not.toBeNull();
      await expect(items.first()).toBeInViewport();
      await shot(page, 'backlog-narrow');
      await page.keyboard.press('Escape');
      await expect.poll(() => focusedIn(xtermContainer(page))).toBe(true);
      await page.keyboard.press('z');
      await expect.poll(got).toBe('z');
      await page.keyboard.press('Control+c');
    } finally {
      const listed = (await request(page, 'backlog:list', {}).catch(() => null)) as { items?: { id: string; prompt?: string }[] } | null;
      for (const i of listed?.items ?? []) if (i.prompt?.includes(token)) await request(page, 'backlog:remove', { id: i.id }).catch(() => {});
      await request(page, 'backlog:resume').catch(() => {});
    }
  });

  test("project details: open, sections, the next project, its terminal, and Esc", async ({ page, tempDir }) => {
    const token = randomUUID().slice(0, 6);
    // One project per desktop, each with a terminal that keeps running.
    const names: string[] = [];
    for (const n of ['a', 'b']) {
      const repo = tempDir.file(`keynav-${n}-${token}`);
      execFileSync('git', ['init', '-q', repo]);
      fs.writeFileSync(join(repo, 'idle.js'), `console.log('idle-${n}-${token}'); setInterval(() => {}, 1 << 30);\n`);
      names.push(repo.split(/[\\/]/).pop()!);
      if (n === 'b') await addDesktop(page);
      await runCommand(page, `cd ${psQuote(repo.replace(/\\/g, '/'))}`);
      await textarea(page).fill(`node ${psQuote(join(repo, 'idle.js').replace(/\\/g, '/'))}`);
      await textarea(page).press('Enter');
      await expect(xtermContainer(page).last()).toContainText(`idle-${n}-${token}`, { timeout: 45_000 });
    }
    await focusXterm(page);
    const panel = page.getByTestId('plan-frame');
    // The page's list of projects names every one of them: its title says which one it is of.
    const title = panel.locator('h2.title');

    // The host lists a new terminal's project a moment after it starts.
    await expect(async () => {
      await runLeader(page, 'project', 'project:open');
      const shown = await title.innerText();
      if (!shown.includes(names[1])) await page.keyboard.press('Escape');
      expect(shown).toContain(names[1]);
    }).toPass({ timeout: 45_000 });
    await shot(page, 'project');
    const section = () => page.evaluate(() => document.activeElement?.closest('[data-testid="plan-frame"] [data-plan-section]')?.getAttribute('data-plan-section') ?? null);
    await runLeader(page, 'project', 'project:next-section');
    await expect.poll(section).not.toBeNull();
    const at = await section();
    await runLeader(page, 'project', 'project:next-section');
    await expect.poll(section).not.toBe(at);
    await runLeader(page, 'project', 'project:prev-section');
    await expect.poll(section).toBe(at);
    await shot(page, 'project-section');
    await page.keyboard.press('Escape');
    await expect(panel).toHaveCount(0);
    await expect.poll(() => focusedIn(xtermContainer(page).last())).toBe(true);

    // From b to a, whichever way the list has them; then a's terminal, on the other desktop.
    await runLeader(page, 'project', 'project:open');
    await expect(title).toContainText(names[1]);
    for (const way of ['project:next', 'project:prev', 'project:prev', 'project:prev', 'project:next']) {
      if ((await title.innerText()).includes(names[0])) break;
      await runLeader(page, 'project', way);
    }
    await expect(title).toContainText(names[0], { timeout: 15_000 });
    await runLeader(page, 'project', 'project:terminal');
    await expect(panel).toHaveCount(0);
    await selectSessionsLens(page);
    await expect(tabs(page).first()).toHaveClass(/active/, { timeout: 10_000 });
  });
});
