// e2e: windows: local shell or ConPTY terminal
import { execFileSync } from 'node:child_process';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { devices, type Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, closeDockedProcesses, desktopSidebar, isWindows, waitForSession } from '../fixtures/index';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * One terminal, one name, on every surface (docs/design/terminal-names.md).
 *
 * The fake is a real program named `claude` (claude.cmd on Windows) started in a git repository. It titles its
 * terminal the way Claude Code does (`OSC 0 ; ✳ <topic>`) and draws a busy turn, so the daemon detects the agent,
 * resolves the terminal's name from its session title and holds it working. The name must then read the same on the
 * pane header, the Inbox card, the Desktops rail and the phone's card — with the project and the host beside it, and
 * the command line only as detail — and still after the window reloads.
 */
test.describe.configure({ mode: 'serial' });

const TOPIC = 'Fix the login flow';
const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

function fakeScript(): string {
  return [
    '[Console]::OutputEncoding = [Text.Encoding]::UTF8',
    '$e = [char]27; $bel = [char]7',
    `[Console]::Out.Write("$e]0;" + [char]0x2733 + " ${TOPIC}$bel")`,
    '$rule = ([string][char]0x2500) * 40',
    "$busy = @('* Reading the login handler.', '', '* Puttering... (3s)', '', $rule, '>', $rule, '  bypass permissions on - esc to interrupt - to manage')",
    '[Console]::Out.Write("$e[2J$e[H" + ($busy -join "`r`n") + "`r`n"); [Console]::Out.Flush()',
    'Start-Sleep -Seconds 600'
  ].join('\n');
}

/** A git repository `name` under `base` holding the fake agent; returns the fake's path. */
function makeFake(base: string, name: string): { repo: string; exe: string } {
  const repo = join(base, name);
  mkdirSync(repo, { recursive: true });
  execFileSync('git', ['init', '-q', '-b', 'main', repo]);
  execFileSync('git', ['-C', repo, '-c', 'user.email=e2e@example.invalid', '-c', 'user.name=e2e', 'commit', '-q', '--allow-empty', '-m', 'init']);
  writeFileSync(join(base, 'fake-claude.ps1'), fakeScript(), 'utf8');
  if (isWindows) {
    const exe = join(base, 'claude.cmd');
    writeFileSync(exe, `@echo off\r\npwsh -NoLogo -NoProfile -File "%~dp0fake-claude.ps1"\r\n`);
    return { repo, exe };
  }
  const exe = join(base, 'claude');
  writeFileSync(exe, `#!/bin/sh\nexec pwsh -NoLogo -NoProfile -File "$(dirname "$0")/fake-claude.ps1"\n`);
  chmodSync(exe, 0o755);
  return { repo, exe };
}

async function openLens(page: Page, id: 'inbox' | 'sessions'): Promise<void> {
  const tab = desktopSidebar(page).locator(`[data-testid="rail-lenses"] [data-lens="${id}"]`);
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

/** This computer's own (system) name, as the backend reported it; `local` when it has not said. */
async function systemName(page: Page): Promise<string> {
  return page.evaluate(async () => {
    const m = (await import('/src/lib/stores/host-identity.svelte.ts' as string)) as { computerNameOf(k: string): string | undefined };
    return m.computerNameOf('local') ?? 'local';
  });
}

/** What the window shows for the terminal, surface by surface. */
async function windowNames(page: Page, project: string): Promise<void> {
  // The header's title is its template: project, then what the agent is on and which agent it is.
  const header = page.locator(`.desktop-content:not(.hidden) [data-block-header][aria-label*="${TOPIC}"]`);
  await expect(header, 'the pane header never named the terminal').toHaveCount(1, { timeout: 60_000 });
  // The command line is the title's tooltip, never its text.
  await expect(header.getByTestId('tile-title')).toHaveAttribute('title', /claude/);

  await expect(header.getByTestId('pane-title')).toHaveText(TOPIC);
  await expect(header.getByTestId('pane-agent')).toHaveText('Claude Code');

  await openLens(page, 'inbox');
  const card = desktopSidebar(page).locator('[data-testid="inbox-working"] li.row').filter({ hasText: TOPIC });
  await expect(card, 'the Inbox never listed the terminal by its name').toHaveCount(1, { timeout: 60_000 });
  await expect(card.locator('.t')).toHaveText(TOPIC);
  const context = card.getByTestId('inbox-card-context');
  await expect(context).toContainText(project);
  await expect(context).toContainText('Claude Code');
  // On the window's own computer, with every card on one host: the host tells the user nothing, so none is named —
  // neither `local` nor the system's hostname.
  await expect(card.getByTestId('inbox-card-host')).toHaveCount(0);
  await expect(context).not.toContainText(/\blocal\b/);
  await expect(context).not.toContainText(await systemName(page));
  await expect(card).toContainText(/on task \d+[sm]/);

  await openLens(page, 'sessions');
  // A desktop's terminals are listed under it once it is expanded (its chevron, on mousedown).
  const closed = desktopSidebar(page).locator('.chev[title="Show what runs here"]');
  for (let i = await closed.count(); i > 0; i--) await closed.first().dispatchEvent('mousedown');
  // The terminal's tree item leads with its project, then its state and its name.
  const row = desktopSidebar(page).getByRole('treeitem', { name: new RegExp(`^${project}, (.+, )?${TOPIC}, terminal`) });
  await expect(row.first(), 'the Desktops rail never named the terminal').toBeVisible({ timeout: 30_000 });
}

test('an agent that titles itself is called the same on the pane, the Inbox, the rail and the phone, and after a reload', async ({ localPage: page, browser, baseURL }, testInfo) => {
  test.setTimeout(240_000);
  const token = randomUUID().slice(0, 8);
  const project = `names-${token}`;
  const base = join(e2eTmpdir(), `beagle-names-${token}`);
  const { repo, exe } = makeFake(base, project);

  await runCommand(page, `Set-Location -LiteralPath '${repo.replace(/'/g, "''")}'`);
  await runCommand(page, `/x ${exe.replace(/\\/g, '/')}`);

  await windowNames(page, project);
  await page.screenshot({ path: testInfo.outputPath('terminal-names-window.png') });

  // The phone: the same name as the card's headline, the same project and host on its context line.
  const context = await browser.newContext({ ...iphone, baseURL });
  try {
    const phone = await context.newPage();
    await phone.goto('/m/');
    await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
    await phone.getByTestId('mobile-tab-terminals').tap();
    const card = phone.getByTestId('mobile-terminal-card').filter({ has: phone.getByTestId('mobile-card-name').filter({ hasText: TOPIC }) });
    await expect.poll(async () => {
      await phone.getByTestId('mobile-refresh').tap().catch(() => {});
      return card.count();
    }, { timeout: 60_000, intervals: [2_000], message: 'the phone never named the terminal' }).toBe(1).catch(async (error) => {
      const cards = await phone.getByTestId('mobile-terminal-card').evaluateAll((els) => els.map((e) => e.getAttribute('aria-label')));
      console.log(`[terminal-names] phone cards: ${JSON.stringify(cards)}\n${(await phone.locator('main').innerText().catch(() => '')).slice(-1500)}`);
      throw error;
    });
    await expect(card.getByTestId('mobile-card-project')).toHaveText(project);
    // One host in view: the phone card names none (no chip, never the system's hostname).
    await expect(card.getByTestId('mobile-card-host')).toHaveCount(0);
    await expect(card.getByTestId('mobile-card-context')).not.toContainText(await systemName(page));
    await phone.screenshot({ path: testInfo.outputPath('terminal-names-phone.png') });
  } finally {
    await context.close();
  }

  // A reload keeps it: the name is the daemon's, not the page's.
  await waitForSession(page, page.url());
  await windowNames(page, project);

  // Shutting the desktop down says which work ends, not only how much.
  await page.evaluate(async () => {
    const at = '/src/lib/stores/';
    const { desktopStore } = (await import(`${at}desktop.svelte.ts`)) as { desktopStore: { activeDesktop: { id: string; name: string } } };
    const { desktopShutdowns } = (await import(`${at}desktop-shutdowns.svelte.ts`)) as { desktopShutdowns: { one(t: { id: string; name: string }): Promise<boolean> } };
    void desktopShutdowns.one({ id: desktopStore.activeDesktop.id, name: desktopStore.activeDesktop.name });
  });
  const rows = page.getByTestId('shutdown-work-row');
  await expect(rows.filter({ hasText: `${TOPIC} · Claude Code` })).toHaveCount(1, { timeout: 30_000 });
  await page.screenshot({ path: testInfo.outputPath('terminal-names-shutdown.png') });
  await page.getByTestId('shutdown-desktop-keep').click();
});
