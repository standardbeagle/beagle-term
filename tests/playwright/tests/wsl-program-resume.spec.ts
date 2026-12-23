// e2e: windows: drives WSL
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  waitForSession,
  resetAppState,
  textarea,
  closeAllSessions,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  destructiveWslAllowed,
  DESTRUCTIVE_WSL_SKIP_REASON,
  xtermContainer,
  focusXterm,
  isWindows, foregroundHostLabel } from '../fixtures';
import { installBackendSocketSeam, waitForLayoutPersisted, waitForRestoreSettled } from '../fixtures/layout-signals';

/**
 * OSC 7577 program resume, end to end on a WSL host (the feature is offered only by Linux daemons).
 *
 * A program in an inline terminal reports how to resume it, MAC'd with the terminal's
 * OSC7577_TOKEN. The daemon is then killed. The reload's restore finds the terminal lost, and the
 * daemon answers with the recorded resume command. The tombstone offers Resume instead of Restart.
 * Resume runs that argv as a fresh block in the same pane.
 *
 * Kills every session daemon in the distro, so it is @destructive (dedicated distro only).
 */

const active = '.desktop-content:not(.hidden) ';
const tombstones = (page: Page) =>
  page.locator(`${active}.execution-block`).filter({ hasText: /session lost/i });

test.describe('OSC 7577 program resume (WSL)', () => {
  test('a program that reported a resume command is offered Resume after a daemon restart, and Resume runs it', { tag: '@destructive' }, async ({ browser }) => {
    test.setTimeout(300_000);
    test.skip(!isWindows, 'WSL tests only run on Windows');
    test.skip(!destructiveWslAllowed(), DESTRUCTIVE_WSL_SKIP_REASON);
    test.skip(!(await checkWslFixture()), 'WSL not available');
    const distro = await getDefaultWslDistro();
    test.skip(!distro, 'no WSL distro');
    test.skip(!(await checkWslSessionServer()), 'WSL session server not deployed');

    const { execSync } = await import('child_process');
    const wslExec = (cmd: string) => {
      try {
        return execSync(`wsl -d ${distro} -- sh -c ${JSON.stringify(cmd)}`, { encoding: 'utf8', stdio: 'pipe' }).trim();
      } catch {
        return '';
      }
    };

    const marker = `resumed-${Date.now()}`;
    const context = await browser.newContext();
    const page = await context.newPage();
    await installBackendSocketSeam(page);
    try {
      await closeAllSessions();
      const url = `/?auto-session=${encodeURIComponent(`wsl://${distro}`)}`;
      await waitForSession(page, url);
      await resetAppState(page);

      await textarea(page).fill('/x bash');
      await textarea(page).press('Enter');
      await expect(xtermContainer(page)).toContainText('$', { timeout: 60_000 });
      await waitForLayoutPersisted(page, (desktops) =>
        desktops.some((d) => (d.attachments ?? []).some((a) => a.kind === 'pty')));

      // The report, as a program would send it: the shell reports for itself ($$), and asks to be
      // resumed as `printf '<marker>\n'`. The token reaches sha256sum on stdin, through a builtin,
      // and is never printed.
      const report =
        `b(){ printf %s "$1" | base64 -w0; }; ` +
        `body="pid=$$:time=$(date +%s):argv=$(b printf),$(b '${marker}\\n')"; ` +
        `mac=$(printf '%s:%s' "$body" "$OSC7577_TOKEN" | sha256sum | cut -d' ' -f1); ` +
        `printf '\\033]7577;%s:mac=%s\\007' "$body" "$mac"; echo reported`;
      await focusXterm(page);
      await page.keyboard.type(report);
      await page.keyboard.press('Enter');
      await expect(xtermContainer(page)).toContainText('reported', { timeout: 15_000 });

      // The record is on the host before the daemon goes (the transcript store writes it async).
      await expect
        .poll(() => wslExec(`find "$HOME" -path '*/transcripts/resume/*.jsonl' -mmin -5 2>/dev/null | head -1`), {
          timeout: 15_000,
          message: 'the daemon never wrote the resume record',
        })
        .not.toBe('');

      // Bracket patterns: a bare pattern would match this sh -c and kill it first (AGENTS.md).
      wslExec(`pkill -KILL -f '[S]essionServer.dll --daemon'; pkill -KILL -f '[w]orkspace-server --daemon'; true`);

      // Reload to '/', never to `url`: a page opened with ?auto-session does not restore the layout
      // (App.svelte: `initialize({ restore: autoSessionUri === null })`), it opens a fresh session,
      // so no restore runs and no tombstone can ever appear. The WSL tab is still the foreground
      // in the persisted layout, so the restore brings it back in front.
      await page.goto('/');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 120_000 });
      // The pane holding the lost terminal is the WSL tab, and it is the one in front. The status
      // bar names the FOREGROUND process's host (the failed run's said "local").
      await expect(
        foregroundHostLabel(page),
        'the restored foreground is not the WSL tab that held the terminal',
      ).toContainText(distro!, { timeout: 120_000 });
      await expect(tombstones(page)).toHaveCount(1, { timeout: 120_000 });
      await waitForRestoreSettled(page);

      const resume = tombstones(page).first().getByTestId('resume-interruption');
      await expect(resume, 'a recorded resume command was not offered').toBeVisible({ timeout: 30_000 });
      await expect(tombstones(page).first().getByTestId('restart-interruption')).toHaveCount(0);
      await resume.click();

      await expect(tombstones(page), 'the tombstone outlived its own Resume').toHaveCount(0, { timeout: 15_000 });
      await expect(xtermContainer(page)).toContainText(marker, { timeout: 60_000 });
      await expect(page.locator(active)).not.toContainText('OSC7577_TOKEN=');
    } finally {
      await context.close();
    }
  });
});
