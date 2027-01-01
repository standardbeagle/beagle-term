import type { Scenario } from '../lib/types';
import { activeDesktop, allDesktops, echoMarker, IDLE, RUNNING, stamp, submit } from './_shared';

/**
 * The fix: where a command runs is decided at the keypress (`captureExecutionTarget` in
 * command-input/submit `handleExecute`) and carried through the PTY-routing await, which waits
 * behind a running command (Terminal.svelte `routeViaPtyDetection`). Before it, the command was
 * sent to whichever tab was in front when routing came back.
 */
export const wrongTabCommand: Scenario = {
  id: 'wrong-tab-command',
  title: 'A queued command runs on the tab it was typed into',
  summary:
    'On desktop A a long command is running; a second command is typed behind it and the user ' +
    'switches to desktop B before it can be routed. The second command must still run on A.',
  claim:
    'A command whose routing is delayed behind a running command executes on the tab it was typed ' +
    'into, never on the tab the user switched to in the meantime.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const { command, marker } = echoMarker('demo-A', id);

    await demo.step('Open two local desktops: A (first tab) and B (second tab)', async () => {
      await demo.openLocal();
      await fx.addDesktop(page, 'local');
      await expect(fx.tabs(page)).toHaveCount(2);
      await fx.switchTo(page, 0);
      await expect(fx.tabs(page).nth(0)).toHaveClass(/active/);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE);
      await demo.caption('Two local desktops. A is in front.');
      await demo.pause(1200);
    });

    await demo.step('On A: start an 8-second command, then type the marker command behind it', async () => {
      await demo.caption('A: Start-Sleep 8 is running — the next command has to wait to be routed.');
      await submit(page, 'Start-Sleep -Seconds 8');
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', RUNNING, { timeout: 15_000 });
      await submit(page, command);
    }, { note: `Marker command: ${command}` });

    await demo.step('Switch to B immediately — before the marker command has run anywhere', async () => {
      await fx.switchTo(page, 1);
      await expect(fx.tabs(page).nth(1)).toHaveClass(/active/);
      await demo.caption('Switched to B while A is still busy. The marker must NOT show up here.');
      // The premise of the whole scenario: the switch happened while the command was pending.
      await expect(
        allDesktops(page).filter({ hasText: marker }),
        'the marker was already printed before the switch — the scenario did not exercise the delayed-routing window'
      ).toHaveCount(0);
    });

    await demo.step('Wait for the marker to be printed on exactly one desktop', async () => {
      await expect(
        allDesktops(page).filter({ hasText: marker }),
        'the marker must appear on exactly one desktop (0 = the command was dropped, 2 = it ran twice)'
      ).toHaveCount(1, { timeout: 45_000 });
    }, { note: 'Counted across every mounted desktop, hidden ones included.' });

    await demo.step('B, the tab in front, received neither the command nor its output', async () => {
      await expect(fx.tabs(page).nth(1)).toHaveClass(/active/);
      await expect(activeDesktop(page)).not.toContainText(id);
      await demo.pause(1500);
    });

    await demo.step('A shows the marker as output of the command typed there', async () => {
      await fx.switchTo(page, 0);
      await expect(fx.tabs(page).nth(0)).toHaveClass(/active/);
      await demo.caption('Back on A: the marker ran here, where it was typed.');
      await expect(fx.executionOutput(page).filter({ hasText: marker })).not.toHaveCount(0);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 20_000 });
      await demo.pause(2000);
    });
  },
};
