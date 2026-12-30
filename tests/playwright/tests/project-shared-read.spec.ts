// e2e: linux and windows: runs bctl.exe there
/**
 * A project's messages are read in ONE place, the daemon's post record (docs/design/shared-attention.md), and every
 * project-level view follows it: the Projects lens's notice count, the mini project view's ✉ badge (which used to be
 * the project summary's polled snapshot of the count) and the phone's project sheet (whose Messages used to list only
 * what needs the user and what is done, so a project's notices were not there at all, read or unread).
 *
 * Two desktop windows (separate browser contexts: two pages with their own stores, as a second window is) and a phone
 * (an iPhone 13 viewport on the mobile shell). A pwsh terminal in a fresh git checkout posts two notices to its project.
 *
 *   1. Window A reads the first (opens it from the project's queue): window B's counts and the phone's row turn read.
 *   2. The phone looks at the project's Messages: the second is read there, and both windows' counts clear.
 *
 * Nothing reloads. "Within" is CLEARS_WITHIN: the daemon broadcasts the read at once, so anything slower is a view
 * waiting for a poll.
 */

import { test, expect, devices, type Page, type Browser, type Locator } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, isWindows, desktopSidebar, runCommand, addDesktop, tabs, selectSessionsLens } from '../fixtures';
import { putAllAway } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const psQuote = (s: string) => `'${s.replace(/'/g, "''")}'`;
/** A read leaves every other client's count within this (the broadcast is immediate; the slack is rendering). */
const CLEARS_WITHIN = 3_000;

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** The active desktop's terminals as text (xterm draws to a canvas). */
const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${active} .inline-pty .xterm`);

async function projectsLens(page: Page): Promise<void> {
  const tab = desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="projects"]');
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

/** The project's row in the Projects lens, and its unread count (absent at zero). */
const projectRow = (p: Page, name: string) => p.locator('[data-testid="projects-lens"] [data-kind="project"]').filter({ hasText: name }).first();
const railCount = (p: Page, name: string) => projectRow(p, name).getByTestId('project-notice-count');
/** The mini project view's line and its ✉ badge (absent at zero). */
const dockBadge = (p: Page, name: string) =>
  p.locator('[data-testid="dock-project-line"]').filter({ hasText: name }).first().locator('[data-badge="notices"]');

test.describe('project messages read once', () => {
  test.setTimeout(300_000);

  test('a project notice read in one window or on the phone is read in every project view', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 8);
    const dir = mkdtempSync(join(e2eTmpdir(), `beagle-project-read-${token}-`));
    const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
    execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
    // A project of its own: a git checkout the session server records once a terminal runs in it.
    const repo = mkdtempSync(join(e2eTmpdir(), `bt-proj-${token}-`));
    execFileSync('git', ['init', '-q', repo]);
    const projectName = repo.split(/[\\/]/).pop()!;
    const first = `First news ${token}`;
    const second = `Second news ${token}`;

    await closeAllSessions();
    await page.goto('/?auto-session');
    await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

    // Every post frame window A hears, for the failure report.
    await page.evaluate(async () => {
      const m = (await import('/src/lib/stores/messages.ts' as string)) as { on(t: string, h: (p: unknown) => void): () => void };
      const w = window as unknown as { __postFrames: string[] };
      w.__postFrames = [];
      for (const t of ['post:changed', 'post:removed', 'notice:changed'])
        m.on(t, (p) => w.__postFrames.push(`${t} ${JSON.stringify(p).slice(0, 300)}`));
    });

    // ---- the poster: a terminal in the project that posts two notices with its own identity --------------
    // The cd puts the console in the project, and the terminal it starts runs there too, so the project has a live
    // terminal and a summary. The notices name the project by its path.
    //
    // It posts only once NO window is looking at it: the daemon reads a terminal's notices when a window has shown
    // that terminal for a dwell (InboxFollow, "attention clears when the user looks"), so a poster in front would
    // read its own notices before any project view could count them. It waits on a flag file instead.
    await runCommand(page, `cd ${psQuote(repo.replace(/\\/g, '/'))}`);
    const flag = join(dir, 'post-now');
    const script = [
      `Set-Location ${psQuote(repo)}`,
      `[Environment]::CurrentDirectory = ${psQuote(repo)}`,
      `Write-Output 'waiting-${token}'`,
      `while (-not (Test-Path ${psQuote(flag)})) { Start-Sleep -Milliseconds 200 }`,
      `& ${psQuote(bc)} notice post --project ${psQuote(repo)} --title ${psQuote(first)} --body 'one'`,
      `& ${psQuote(bc)} notice post --project ${psQuote(repo)} --title ${psQuote(second)} --body 'two'`,
      `Write-Output 'posted-${token}'`
    ].join('; ');
    // Run from the console (not `/tile`), so the terminal is launched in the console's folder: on Windows the session
    // server knows a terminal's project from where it was launched.
    await textarea(page).fill(`pwsh -NoLogo -NoProfile -NoExit -EncodedCommand ${Buffer.from(script, 'utf16le').toString('base64')}`);
    await textarea(page).press('Enter');
    await expect.poll(() => screens(page), { timeout: 60_000, message: 'the poster never started' }).toContain(`waiting-${token}`);

    // Both windows look at a second desktop, away from the poster.
    await addDesktop(page);
    const windowB = await (await browser.newContext({ baseURL })).newPage();
    await windowB.goto('/');
    await expect(windowB.locator(`${active} .command-input textarea`)).toBeAttached({ timeout: 30_000 });
    await selectSessionsLens(windowB);
    const lastTab = tabs(windowB).last();
    await expect(tabs(windowB)).toHaveCount(2, { timeout: 15_000 });
    await lastTab.click();
    await expect(lastTab).toHaveClass(/active/, { timeout: 5_000 });
    writeFileSync(flag, 'go');
    const phone = await openPhone(browser, baseURL);
    const shoot = async (p: Page, name: string) => {
      const path = testInfo.outputPath(`${name}.png`);
      await p.screenshot({ path, fullPage: true }).catch(() => {});
      await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
    };

    try {
      // ---- every view starts at two unread --------------------------------------------------------
      for (const w of [page, windowB]) {
        await projectsLens(w);
        await expect(railCount(w, projectName), 'the project row never counted its notices').toHaveText('2', { timeout: 45_000 });
        await expect(dockBadge(w, projectName), 'the mini view never counted its notices').toHaveText('✉2', { timeout: 45_000 });
      }

      await phone.getByTestId('mobile-refresh').tap();
      await phone.getByTestId('mobile-tab-terminals').tap();
      await phone.getByTestId('mobile-terminals-by-project').tap();
      const group = phone.getByTestId('mobile-project').filter({ hasText: projectName }).first();
      await expect(group, 'the project never reached the phone').toBeVisible({ timeout: 45_000 });
      await group.getByTestId('mobile-project-open').tap();
      const sheet = phone.getByTestId('mobile-project-screen');
      await expect(sheet).toBeVisible();
      // The Messages panel is mounted beside the Terminals tab the sheet opens on: its rows are there, not yet looked at.
      const phoneRow = (title: string) => sheet.locator('[data-panel="messages"] [data-testid="mobile-row"]').filter({ hasText: title });
      await expect(phoneRow(first)).toHaveAttribute('data-unread', 'true', { timeout: 15_000 });
      await expect(phoneRow(second)).toHaveAttribute('data-unread', 'true');
      await expect(phoneRow(first)).toHaveAttribute('data-section', 'notice');

      // ---- 1. window A reads the first, from the project's queue -----------------------------------
      await railCount(page, projectName).click();
      const queue = page.getByTestId('project-notices');
      await expect(queue).toBeVisible({ timeout: 10_000 });
      await queue.getByTestId('project-notice').filter({ hasText: first }).getByTestId('notice-row').click();
      await expect(railCount(page, projectName)).toHaveText('1', { timeout: CLEARS_WITHIN });
      await expect(dockBadge(page, projectName)).toHaveText('✉1', { timeout: CLEARS_WITHIN });
      await expect(railCount(windowB, projectName), 'window B kept the read notice unread').toHaveText('1', { timeout: CLEARS_WITHIN });
      await expect(dockBadge(windowB, projectName), 'window B’s mini view waited for a poll').toHaveText('✉1', { timeout: CLEARS_WITHIN });
      // Read before the phone looked at this tab: it leaves the list for "Earlier".
      await expect(phoneRow(first), 'the phone kept listing the read notice').toHaveCount(0, { timeout: CLEARS_WITHIN });
      await expect(phoneRow(second)).toHaveAttribute('data-unread', 'true');
      await shoot(windowB, 'window-b-after-desktop-read');

      // ---- 2. the phone looks at the project's Messages: the second is read everywhere ----------------
      await sheet.locator('[data-testid="mobile-project-tabs-tab"][data-tab="messages"]').tap();
      await expect(phoneRow(second)).not.toHaveAttribute('data-unread', /.*/, { timeout: CLEARS_WITHIN });
      await shoot(phone, 'phone-messages-read');
      for (const w of [page, windowB]) {
        await expect(railCount(w, projectName), 'a window kept the phone’s read notice unread').toHaveCount(0, { timeout: CLEARS_WITHIN });
        await expect(dockBadge(w, projectName), 'a window’s mini view kept the phone’s read notice unread').toHaveCount(0, { timeout: CLEARS_WITHIN });
      }
      // Read, not gone. The phone keeps the one read under the reader; the other is behind Earlier. In window A the one
      // its column shows stays listed, and the one the phone read left for Earlier.
      await expect(phoneRow(second)).toBeVisible();
      await sheet.getByTestId('mobile-messages-earlier').tap();
      await expect(phoneRow(first)).toBeVisible();
      await expect(queue.getByTestId('project-notice').filter({ hasText: first })).toBeVisible();
      await expect(queue.getByTestId('project-notice').filter({ hasText: second })).toHaveCount(0);
      await queue.getByTestId('notices-earlier').click();
      await expect(queue.getByTestId('project-notice').filter({ hasText: second })).toBeVisible();
      await expect(queue.getByTestId('project-notice').filter({ hasText: second })).not.toHaveClass(/unread/);
    } catch (error) {
      // What the window holds, to tell "never posted" from "posted under another key".
      const held = await page.evaluate(async () => {
        const m = (await import('/src/lib/stores/posts.svelte.ts' as string)) as { notices: { all: Array<{ windowKey: string; title: string | null; readAt: string | null }> } };
        return m.notices.all.map((n) => `${n.windowKey} | ${n.title} | ${n.readAt ?? 'unread'}`);
      }).catch((e) => [`(could not read: ${e})`]);
      const rows = await page.locator('[data-testid="projects-lens"] [data-prow]').evaluateAll((els) => els.map((e) => `${e.getAttribute('data-kind')}: ${e.getAttribute('data-prow')}`)).catch(() => []);
      const frames = await page.evaluate(() => (window as unknown as { __postFrames?: string[] }).__postFrames ?? []).catch(() => []);
      console.log(`[project-shared-read] frames:\n${frames.join('\n')}`);
      console.log(`[project-shared-read] notices:\n${held.join('\n')}\nrail rows:\n${rows.join('\n')}\ntile:\n${(await screens(page).catch(() => '')).slice(-1500)}`);
      await shoot(page, 'window-a-failure');
      await shoot(windowB, 'window-b-failure');
      await shoot(phone, 'phone-failure');
      throw error;
    } finally {
      await phone.context().close();
      await windowB.context().close();
      // The notices outlive their terminal, and would open over the next spec's page.
      await putAllAway(page).catch((e) => console.log(`[project-shared-read] notices stay: ${e}`));
      await closeAllSessions();
    }
  });
});
