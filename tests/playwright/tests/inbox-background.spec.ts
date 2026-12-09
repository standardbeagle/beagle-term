import { mkdirSync, writeFileSync, chmodSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, closeDockedProcesses, desktopSidebar, isWindows, addDesktop, tabs } from '../fixtures/index';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * An agent whose turn is over while work it started still runs is "background" in the Inbox's Working
 * — never a "finished" row in To review — and becomes finished only when that work ends. A turn whose
 * only remaining work is shells that finished subagents left behind ("waiting on 2 shells" panel rows)
 * is finished at once: those agents have reported.
 *
 * The fake is a real program named `claude` (claude.cmd on Windows) that draws Claude Code's chrome:
 * a busy turn ("esc to interrupt"), then the footer Claude Code 2.1.335 draws between turns with a
 * background agent ("· 1 background task ·" over its panel row), then, once the test drops a release
 * file, the same footer with nothing behind it. The daemon reads the screen (no hook runs here: the
 * hook's path is the unit suites'), holds the turn in background, and the window renders its word.
 */
test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

/** The fake agent's frames, drawn by pwsh so the box-drawing characters reach the PTY intact. */
function fakeScript(release: string, parked = false): string {
  return [
    '[Console]::OutputEncoding = [Text.Encoding]::UTF8',
    '$e = [char]27',
    '$rule = ([string][char]0x2500) * 40',
    '$agentRow = "  " + [char]0x25EF + " general-purpose  Run the suites"',
    'function Frame([string[]]$lines) { [Console]::Out.Write("$e[2J$e[H" + ($lines -join "`r`n") + "`r`n"); [Console]::Out.Flush() }',
    "$busy = @('* Starting the suites in the background.', '', '* Puttering... (3s)', '', $rule, '>', $rule, '  bypass permissions on - esc to interrupt - to manage')",
    "$waiting = @('* Started a subagent on the suites; I will pick up its results.', '', $rule, '>', $rule, '  bypass permissions on - 1 background task - /tasks to see subagents', '', '  main', $agentRow)",
    "$done = @('* Done. All suites pass.', '', $rule, '>', $rule, '  bypass permissions on - to manage')",
    // A subagent that reported and only waits on the CI watcher it left: Claude Code's own panel row for it.
    '$parkedRow = "  " + [char]0x25EF + " general-purpose  waiting on 2 shells - Watch CI for the PR - since 8:10 AM"',
    "$parked = @('* All PRs are merged.', '', $rule, '>', $rule, '  bypass permissions on - 2 shells - to manage', '', '  main', $parkedRow)",
    ...(parked ? ['Frame $busy; Start-Sleep -Seconds 7', 'Frame $parked', 'Start-Sleep -Seconds 600'] : []),
    // A turn the daemon counts: longer than its 5s minimum.
    'Frame $busy; Start-Sleep -Seconds 7',
    'Frame $waiting',
    `while (-not (Test-Path -LiteralPath '${release.replace(/'/g, "''")}')) { Start-Sleep -Milliseconds 300 }`,
    'Frame $done',
    'Start-Sleep -Seconds 600'
  ].join('\n');
}

function makeFake(base: string, parked = false): { exe: string; release: string } {
  mkdirSync(base, { recursive: true });
  const release = join(base, 'release');
  const ps1 = join(base, 'fake-claude.ps1');
  writeFileSync(ps1, fakeScript(release, parked), 'utf8');
  if (isWindows) {
    const exe = join(base, 'claude.cmd');
    writeFileSync(exe, `@echo off\r\npwsh -NoLogo -NoProfile -File "%~dp0fake-claude.ps1"\r\n`);
    return { exe, release };
  }
  const exe = join(base, 'claude');
  writeFileSync(exe, `#!/bin/sh\nexec pwsh -NoLogo -NoProfile -File "$(dirname "$0")/fake-claude.ps1"\n`);
  chmodSync(exe, 0o755);
  return { exe, release };
}

async function openLens(page: Page, id: 'inbox' | 'sessions'): Promise<void> {
  const tab = desktopSidebar(page).locator(`[data-testid="rail-lenses"] [data-lens="${id}"]`);
  await expect(tab).toBeVisible({ timeout: 15_000 });
  if ((await tab.getAttribute('aria-selected')) !== 'true') await tab.click();
  await expect(tab).toHaveAttribute('aria-selected', 'true');
}

test('an agent waiting on its own background work is background, and finished only when the work ends', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  const base = join(e2eTmpdir(), `beagle-inbox-bg-${randomUUID().slice(0, 8)}`);
  const { exe, release } = makeFake(base);

  // A second desktop to look away to later (made now, while the desktop tabs are on screen).
  await addDesktop(page);
  await tabs(page).first().click();
  await expect(tabs(page).first()).toHaveClass(/active/, { timeout: 5_000 });

  // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
  await runCommand(page, `/x ${exe.replace(/\\/g, '/')}`);
  await openLens(page, 'inbox');

  const sidebar = desktopSidebar(page);
  const working = sidebar.locator('[data-testid="inbox-working"] li.row[data-background]');
  await expect(working, 'the paused turn never reached Working as "background"').toHaveCount(1, { timeout: 60_000 });
  await expect(working).toContainText('background: 1 subagent');
  await expect(working.locator('[data-testid="inbox-subagents"]')).toContainText('Run the suites');
  // The calm orb, not the live turn's.
  await expect(working.locator('.lead')).toHaveAttribute('data-s', 'running');

  // The old reading called this finished within a second and a half of the footer appearing; hold on
  // long enough for that to have happened, and it must not have.
  await page.waitForTimeout(5_000);
  const finished = sidebar.locator('[data-testid="inbox-review"] li.row[data-kind="outcome"]');
  await expect(finished).toHaveCount(0);
  await expect(working).toHaveCount(1);

  // A turn that ends in front of the user is read as it ends (process-attention's `watching`), so it
  // would never be listed: look away to another desktop first, as a user waiting on it would.
  await openLens(page, 'sessions');
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/, { timeout: 5_000 });
  await openLens(page, 'inbox');

  // The background work ends; the turn is now really over.
  writeFileSync(release, '');
  await expect(finished.filter({ hasText: 'finished' }), 'the turn never finished once its background work ended')
    .toHaveCount(1, { timeout: 60_000 });
  await expect(working).toHaveCount(0);
});

test('a turn whose subagents have all reported is finished, whatever shells they left running', async ({ localPage: page }) => {
  test.setTimeout(120_000);
  const base = join(e2eTmpdir(), `beagle-inbox-parked-${randomUUID().slice(0, 8)}`);
  const { exe } = makeFake(base, true);

  await addDesktop(page);
  await tabs(page).first().click();
  await expect(tabs(page).first()).toHaveClass(/active/, { timeout: 5_000 });
  await runCommand(page, `/x ${exe.replace(/\\/g, '/')}`);

  // Look away, so the ended turn is listed rather than read as it ends.
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/, { timeout: 5_000 });
  await openLens(page, 'inbox');

  const sidebar = desktopSidebar(page);
  const finished = sidebar.locator('[data-testid="inbox-review"] li.row[data-kind="outcome"]').filter({ hasText: 'finished' });
  await expect(finished, 'a turn with only parked subagents never finished').toHaveCount(1, { timeout: 60_000 });
  await expect(finished).toContainText('2 shells still running');
  await expect(sidebar.locator('[data-testid="inbox-working"] li.row[data-background]')).toHaveCount(0);
});
