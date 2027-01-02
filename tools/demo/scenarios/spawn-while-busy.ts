import type { Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { IDLE, RUNNING, stamp, submit } from './_shared';

/**
 * The path to "a second process on a busy session manager" is the one a user has: `/x <shell>`
 * typed while a command runs. The command input stays enabled during execution, and
 * terminal/command-launch `handlePtySlashCommand` handles `/x` synchronously — `createInlinePtyExecution`
 * sends `process:spawn` for the SAME session manager whose runspace is busy.
 *
 * The scenario asserts the observable outcome only (terminal up and answering while the first
 * command still runs, no "busy" error block). It does not know WHICH read on the busy runspace
 * used to refuse the spawn; that is the backend change's business.
 */
export const spawnWhileBusy: Scenario = {
  id: 'spawn-while-busy',
  title: 'An inline terminal starts while the session is busy running a command',
  summary:
    'A long command is running in a tab. `/x pwsh` is typed in the same tab, which spawns a PTY ' +
    'process on the same session manager. The terminal must start and be usable while the ' +
    'first command is still running.',
  claim:
    'Spawning an inline PTY against a session manager that is busy running a command succeeds ' +
    'instead of failing with "session is busy".',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const errors = page.locator(`${ACTIVE}.error-message`);

    await demo.step('Start a long-running command', async () => {
      await demo.openLocal();
      await submit(page, 'Start-Sleep -Seconds 60');
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', RUNNING, { timeout: 15_000 });
      await demo.caption('Start-Sleep 60 is running: this session\'s runspace is busy.');
      await demo.pause(1200);
    });

    await demo.step('While it runs, open an inline terminal with /x pwsh', async () => {
      await submit(page, '/x pwsh');
      await expect(fx.activePty(page), 'the inline terminal never appeared').toBeVisible({ timeout: 25_000 });
      await expect(fx.xtermContainer(page), 'the shell in the terminal never printed a prompt')
        .toContainText('PS', { timeout: 25_000 });
      await expect(
        fx.textarea(page),
        'the long command had already finished — the terminal was not spawned against a BUSY session'
      ).toHaveAttribute('placeholder', RUNNING);
      await expect(errors.filter({ hasText: /busy/i }), 'the spawn was refused as busy').toHaveCount(0);
      await demo.caption('The terminal started while the first command is still running.');
      await demo.pause(1500);
    }, { note: 'Same tab, same session manager: the PTY is a second daemon process beside the busy runspace.' });

    await demo.step('The terminal is live: a command typed into it answers', async () => {
      await fx.typeInXterm(page, `Write-Output ('pty-' + '${id}')`);
      await expect
        .poll(() => fx.readXtermContent(page), { timeout: 20_000, message: 'the terminal did not echo the command\'s output' })
        .toContain(`pty-${id}`);
      await expect(fx.textarea(page), 'the long command finished before the terminal was exercised')
        .toHaveAttribute('placeholder', RUNNING);
      await demo.caption('Typed into the terminal and got an answer — the long command is STILL running.');
      await demo.pause(2000);
    });

    await demo.step('Clean up: exit the terminal and cancel the long command', async () => {
      await fx.typeInXterm(page, 'exit');
      await expect(fx.activePty(page)).toHaveCount(0, { timeout: 20_000 });
      // Ctrl+C belongs to a focused terminal; give it to the command input instead.
      await fx.textarea(page).click();
      await fx.textarea(page).press('Control+c');
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 20_000 });
      await expect(errors.filter({ hasText: /busy/i })).toHaveCount(0);
      await demo.pause(1000);
    });
  },
};
