import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { blocks, IDLE } from './_shared';

/**
 * The fix: GitStatusWidget.svelte loads the merge state by itself when the status it is bound to
 * reports conflicts (`hasConflicts` → `git:mergeState` → GitConflictWidget), instead of sitting
 * at "Loading conflict state..." or a bare banner.
 *
 * Selectors (no existing spec drives this widget, so they are read from source):
 *   widgets/GitStatusWidget.svelte   → `.git-status-card`, `.conflict-banner`
 *   widgets/GitConflictWidget.svelte → `.git-conflict-card`, `.operation-badge`, `.conflict-count`,
 *                                      `.conflict-file-path`
 * The status object comes from `Get-GitStatus` (Core/PowerShell/Scripts/GitFunctions.ps1) —
 * that function, not native `git status`, is what emits the widget-bearing object.
 */
export const mergeConflictUi: Scenario = {
  id: 'merge-conflict-ui',
  title: 'The git status widget shows the conflict view during a real merge',
  summary:
    'A throwaway repository is built in the terminal with two branches that change the same ' +
    'line, and `git merge` is run. Get-GitStatus must then show the conflict view with the ' +
    'conflicted file — loaded, not stuck loading.',
  claim:
    'While a merge with conflicts is in progress, the git status widget loads and shows the ' +
    'conflict view listing the conflicted file.',
  requires: ['local', 'git'],

  async run(demo) {
    const { page, fx, expect } = demo;

    // The directory is made here (same host as the local session) so the command line carries a
    // literal path — no path scraping out of the DOM. Everything git does happens in the terminal.
    const parent = mkdtempSync(join(tmpdir(), 'beagle-demo-merge-'));
    const repo = join(parent, 'repo');
    demo.onCleanup(async () => {
      // Step the session out of the directory first: Windows will not delete a live cwd.
      await fx.runCommand(page, 'Set-Location $HOME').catch(() => {});
      rmSync(parent, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
    });

    const run = async (command: string, expectText: string) => {
      await fx.runCommand(page, command);
      await expect(blocks(page).last(), `setup command did not report "${expectText}"`).toContainText(expectText, { timeout: 30_000 });
    };

    await demo.step('Create a repository with one committed file', async () => {
      await demo.openLocal();
      await demo.caption('Building a throwaway git repository in the terminal.');
      await run(
        `New-Item -ItemType Directory -Path '${repo}' | Out-Null; Set-Location '${repo}'; ` +
          'git init -q -b main; git config user.email demo@example.invalid; git config user.name Demo; ' +
          'git config commit.gpgsign false; git config core.autocrlf false; ' +
          "Set-Content -Path f.txt -Value 'base line'; git add f.txt; git commit -q -m base; " +
          "'repo-' + 'ready'",
        'repo-ready'
      );
    }, { note: repo });

    await demo.step('Make two branches change the same line', async () => {
      // Starts with a cmdlet on purpose: a line whose FIRST word is a native executable is routed
      // to an inline PTY and the whole rest of the line becomes that program's arguments.
      await run(
        `Set-Location '${repo}'; git checkout -q -b feature; Set-Content -Path f.txt -Value 'feature line'; git commit -q -am feature; ` +
          "git checkout -q main; Set-Content -Path f.txt -Value 'main line'; git commit -q -am main; " +
          "'branches-' + 'ready'",
        'branches-ready'
      );
      await demo.pause(800);
    });

    await demo.step('Run the real merge — it stops on a conflict', async () => {
      await demo.caption('git merge feature — both branches changed f.txt.');
      // Typed bare, as a user would: `git` is a native program, so it runs in an inline terminal.
      // Its output is read from the terminal buffer and its end from the terminal exiting.
      await fx.textarea(page).fill('git merge feature');
      await fx.textarea(page).press('Enter');
      await expect
        .poll(() => fx.readXtermContent(page), { timeout: 30_000, message: 'git merge never reported a conflict' })
        .toMatch(/CONFLICT/);
      await expect(fx.activePty(page), 'git merge did not exit').toHaveCount(0, { timeout: 20_000 });
      await demo.pause(1500);
    });

    await demo.step('Get-GitStatus: the widget loads the conflict view', async () => {
      await fx.runCommand(page, 'Get-GitStatus');
      const status = page.locator(`${ACTIVE}.git-status-card`).last();
      await expect(status, 'Get-GitStatus did not render the git status widget').toBeVisible({ timeout: 20_000 });

      const conflict = page.locator(`${ACTIVE}.git-conflict-card`).last();
      await expect(
        conflict,
        'the conflict view never loaded — the widget is still at its banner / "Loading conflict state..."'
      ).toBeVisible({ timeout: 30_000 });
      await expect(conflict.locator('.conflict-count')).toHaveText('1 conflict');
      await expect(conflict.locator('.conflict-file-path')).toHaveText('f.txt');
      await expect(page.locator(`${ACTIVE}.conflict-banner`, { hasText: 'Loading conflict state' })).toHaveCount(0);
      await conflict.scrollIntoViewIfNeeded();
      await demo.caption('The conflict view is loaded: MERGE, 1 conflict, f.txt listed.');
      await demo.pause(2500);
    }, { note: 'Asserted while the merge is still in progress (MERGE_HEAD exists).' });

    await demo.step('The merge is genuinely in progress in the repository', async () => {
      // Proves the view above described a live merge, not a stale object.
      await fx.runCommand(page, "if (Test-Path .git/MERGE_HEAD) { 'merge-' + 'in-progress' } else { 'merge-' + 'absent' }");
      await expect(blocks(page).last()).toContainText('merge-in-progress', { timeout: 15_000 });
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE);
      await demo.pause(1000);
    });
  },
};
