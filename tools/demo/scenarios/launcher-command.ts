import type { Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { blocks, echoMarker, IDLE, stamp, toasts } from './_shared';

/**
 * The launcher is the empty-desktop input (ConnectionAutocomplete.svelte, mode "empty-desktop":
 * `.autocomplete-input`; with no matching connection it shows `.autocomplete-hint` "Press Enter
 * to run: …" and Enter calls `onRunCommand`). App.svelte `handleRunCommand` creates the local
 * process and queues the command in `pendingLaunches` until that tab has a session — it used to
 * fire after a fixed delay, long before a cold connect finished, and the command was dropped.
 */
export const launcherCommand: Scenario = {
  id: 'launcher-command',
  title: 'A command typed into the empty-desktop launcher runs once the session is ready',
  summary:
    'A new desktop has no process, only the launcher. A command typed there creates a local ' +
    'PowerShell tab and must run in it when its session comes up.',
  claim:
    'A command entered in the launcher of an empty desktop is executed in the process created ' +
    'for it as soon as the session is ready — it is not dropped.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const { command, marker } = echoMarker('launcher', id);
    const launcher = page.locator(`${ACTIVE}.autocomplete-input`);

    await demo.step('Open the app and add a new, empty desktop', async () => {
      await demo.openLocal();
      const before = await fx.tabs(page).count();
      await fx.clickNewDesktop(page);
      await expect(fx.tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
      await fx.tabs(page).nth(before).click();
      await expect(fx.tabs(page).nth(before)).toHaveClass(/active/);
      await expect(launcher).toBeVisible({ timeout: 10_000 });
      // ConnectionAutocomplete.svelte: `.empty-title`
      await expect(page.locator(`${ACTIVE}.empty-title`)).toHaveText('No active processes.');
      await demo.caption('A new desktop: no process yet, only the launcher.');
      await demo.pause(1200);
    });

    await demo.step('Type a command into the launcher', async () => {
      await launcher.fill(command);
      // If any connection matched the text, Enter would pick that connection instead of running.
      await expect(page.locator(`${ACTIVE}.autocomplete-hint`)).toContainText('Press Enter to run');
      await demo.caption('Typed into the launcher — no session exists for it yet.');
      await demo.pause(1200);
    }, { note: `Command: ${command}` });

    await demo.step('Press Enter: a local tab is created and the command runs in it', async () => {
      await launcher.press('Enter');
      await expect(
        blocks(page).filter({ hasText: marker }),
        'the launcher command never produced its output on the new desktop — it was dropped'
      ).toHaveCount(1, { timeout: 60_000 });
      await expect(fx.executionOutput(page).filter({ hasText: marker })).not.toHaveCount(0);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 30_000 });
      // A dropped or failed launch is reported with a toast that quotes the command.
      await expect(toasts(page).filter({ hasText: id })).toHaveCount(0);
      await demo.caption('The command ran in the process that was created for it.');
      await demo.pause(2000);
    });

    await demo.step('The new tab is an ordinary session: a follow-up command runs', async () => {
      const followUp = echoMarker('launcher-followup', id);
      await fx.runCommand(page, followUp.command);
      await expect(fx.executionOutput(page).filter({ hasText: followUp.marker })).not.toHaveCount(0);
      await demo.pause(1200);
    });
  },
};
