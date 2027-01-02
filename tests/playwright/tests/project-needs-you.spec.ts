// e2e: linux and windows: sets up its programs another way there
/**
 * "This says it needs me but I can't figure out what to do": the project's page for an agent that stopped at its own
 * start-up question in a terminal no desktop shows, as one started from the backlog is.
 *
 * A fake `claude` in a fresh git checkout draws Claude's trust question and reports it the way a program does
 * (OSC 7501, blocked on a permission). Everything after that is real: the daemon's why-line, the project summary, the
 * Projects view's line and the page. The page leads with the question, lists it once, and its one button puts the
 * terminal on the desktop in front, with the question on screen and nothing typed into it.
 */
import { mkdirSync, writeFileSync, chmodSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page, TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, closeDockedProcesses, addDesktop, tabs, isWindows } from '../fixtures/index';

const ACTIVE = '.desktop-content:not(.hidden)';
const ASK = 'Trust this folder?';

test.afterEach(async ({ localPage }) => {
  // The fake waits for ten minutes: end it, or a later spec counts it as an agent.
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** Claude's trust question, its safe answer highlighted, reported as a permission; it says so if a key ever arrives. */
function makeFake(base: string): string {
  mkdirSync(base, { recursive: true });
  const msg = Buffer.from('trust this folder').toString('base64');
  writeFileSync(join(base, 'fake-claude.ps1'), [
    '[Console]::OutputEncoding = [Text.Encoding]::UTF8',
    '$e = [char]27',
    `[Console]::Out.Write("$e]7501;state=blocked:kind=permission:app=claude-code:msg=${msg}$e\\")`,
    '[Console]::Out.Write("$e[2J$e[H" + (@(" Trust this folder?", "", " > No, exit", "   Yes, I trust this folder") -join "`r`n") + "`r`n")',
    '[Console]::Out.Flush()',
    'for ($i = 0; $i -lt 3000; $i++) { if ([Console]::KeyAvailable) { [void][Console]::ReadKey($true); [Console]::Out.Write("KEY-RECEIVED`r`n") }; Start-Sleep -Milliseconds 200 }'
  ].join('\n'), 'utf8');
  if (isWindows) {
    const exe = join(base, 'claude.cmd');
    writeFileSync(exe, `@echo off\r\npwsh -NoLogo -NoProfile -File "%~dp0fake-claude.ps1"\r\n`);
    return exe;
  }
  const exe = join(base, 'claude');
  writeFileSync(exe, `#!/bin/sh\nexec pwsh -NoLogo -NoProfile -File "$(dirname "$0")/fake-claude.ps1"\n`);
  chmodSync(exe, 0o755);
  return exe;
}

/** Starts the fake in `cwd` over the page's bus and records it on no desktop, as the backlog starts an agent. */
async function spawnUnplaced(page: Page, command: string, cwd: string): Promise<string> {
  return page.evaluate(async ({ command, cwd }) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const msgs = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    const sm = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sm) throw new Error('no session manager on the active desktop');
    const correlationId = crypto.randomUUID();
    return await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('process:spawned never came')); }, 30_000);
      const off = msgs.on('process:spawned', (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer);
        off();
        resolve(String(p.processId ?? p.sessionId));
      });
      msgs.send('process:spawn', { sessionManagerId: sm, command, args: [], cwd, cols: 100, rows: 30, correlationId, usePty: true });
    });
  }, { command, cwd });
}

const screens = (page: Page) => page.evaluate((selector) => [...document.querySelectorAll(selector)].map((el) => {
  const term = (el as HTMLElement & { __beagleXterm?: { buffer: { active: { length: number;
    getLine(i: number): { translateToString(trim?: boolean): string } | undefined } } } }).__beagleXterm;
  if (!term) return '';
  const b = term.buffer.active;
  return Array.from({ length: b.length }, (_, i) => b.getLine(i)?.translateToString(true) ?? '').join('\n');
}).join('\n'), `${ACTIVE} .xterm`);

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
}

test('the project page leads with the question and opens the terminal that asks it, though no desktop shows it', async ({ localPage: page, tempDir }, info) => {
  test.setTimeout(180_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const repo = tempDir.file(`bt-asks-${token}`);
  execFileSync('git', ['init', '-q', repo]);
  const name = repo.split(/[\\/]/).pop()!;

  // A second desktop throughout: the terminal goes to the one in front and the other gains nothing.
  const home = (await tabs(page).count()) - 1;
  await addDesktop(page);
  await tabs(page).nth(home).click();
  await expect(tabs(page).nth(home)).toHaveClass(/active/, { timeout: 10_000 });
  await expect(page.locator(`${ACTIVE} .command-input textarea`).first()).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  const pid = await spawnUnplaced(page, makeFake(tempDir.file('bin')), repo);

  // ---- the project's line says what is asked, not only that something is -------------------------------
  await page.getByRole('tab', { name: /^Projects/ }).click();
  const line = page.locator('[data-testid="dock-project-line"]').filter({ hasText: name }).first();
  await expect(line).toBeVisible({ timeout: 60_000 });
  await expect(line).toHaveAttribute('data-state', 'needs-input', { timeout: 60_000 });
  await expect(line).toHaveAttribute('aria-label', /Trust this folder\?/, { timeout: 30_000 });
  await line.click();

  // ---- the page: the question first, once, with one filled button ----------------------------------------
  const panel = page.getByTestId('plan-frame');
  const row = panel.locator(`[data-testid="plan-waits"][data-process-id="${pid}"]`);
  await expect(row.locator('.t')).toHaveText(ASK, { timeout: 30_000 });
  await expect(panel.getByTestId('project-next')).toHaveText(`You: ${ASK}`);
  await expect(panel.locator('section h3').first()).toHaveText('Needs you');
  await expect(panel.getByTestId('plan-waits').filter({ hasText: ASK }), 'the page lists it more than once').toHaveCount(1);
  // The daemon lists a terminal as unplaced after a grace period; the page then says where a press puts it.
  await expect(row.getByTestId('asked-where')).toContainText(/Opens on /, { timeout: 45_000 });
  await expect(row.locator('.primary')).toHaveCount(1);
  // The figures have tabs of their own, and the tab with the question says so from every one of them.
  const now = panel.locator('[data-tab="now"]');
  await expect(now).toHaveAttribute('aria-selected', 'true');
  await expect(panel.getByTestId('project-runs')).toBeHidden();
  await panel.locator('[data-tab="checks"]').click();
  await expect(row).toBeHidden();
  await expect(now).toContainText('1');
  await shoot(page, info, 'panel-light-checks');
  await now.click();
  await shoot(page, info, 'panel-light-wide');
  await page.emulateMedia({ colorScheme: 'dark' });
  await shoot(page, info, 'panel-dark-wide');
  await page.emulateMedia({ colorScheme: 'light' });
  const size = page.viewportSize() ?? { width: 1280, height: 720 };
  await page.setViewportSize({ width: 620, height: 800 });
  await shoot(page, info, 'panel-light-narrow');
  const box = (await row.boundingBox())!;
  const button = (await row.getByRole('button', { name: /^Open the terminal/ }).boundingBox())!;
  expect(button.x + button.width, 'the button runs out of its row').toBeLessThanOrEqual(box.x + box.width + 1);
  await page.setViewportSize(size);

  // ---- the button: the terminal on this desktop, the question on screen, nothing answered -----------------
  await row.getByRole('button', { name: /^Open the terminal/ }).click();
  await expect(panel).toHaveCount(0, { timeout: 15_000 });
  await expect.poll(() => screens(page), { timeout: 30_000, message: 'the question never came on screen' }).toContain('Yes, I trust this folder');
  expect(await screens(page), 'the window typed into the agent').not.toContain('KEY-RECEIVED');
  await page.getByRole('tab', { name: /^Desktops/ }).click();
  await expect(tabs(page).nth(home)).toHaveClass(/active/);
  await shoot(page, info, 'terminal-at-the-question');
});
