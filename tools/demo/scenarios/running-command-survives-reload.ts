import type { Scenario } from '../lib/types';
import { blocks, echoMarker, IDLE, RUNNING, stamp, submit } from './_shared';

const TOTAL_TICKS = 240; // × 500ms = 2 minutes: far longer than the scenario needs before Ctrl+C

/**
 * The fix: a command still running when the page reloads comes back OPEN (restore-transcripts.ts
 * `restoreTranscript` / `isStillRunning`), keeps receiving its output, and is still the thing
 * Ctrl+C cancels — instead of a finished-looking block over a session that is silently busy.
 */
export const runningCommandSurvivesReload: Scenario = {
  id: 'running-command-survives-reload',
  title: 'A running command survives a page reload, and Ctrl+C still stops it',
  summary:
    'A long command that prints a line every half second is started, then the page is ' +
    'reloaded. The block must come back still running, keep printing, and stop on Ctrl+C.',
  claim:
    'After a page reload a still-running command is restored as running, its output keeps ' +
    'arriving, and Ctrl+C cancels it.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const tick = `tick-${id}-`;
    // The header shows `tick-<id>-$_`, so the block is findable by text; only output lines
    // carry a number after the prefix.
    const command = `1..${TOTAL_TICKS} | ForEach-Object { "${tick}$_"; Start-Sleep -Milliseconds 500 }`;
    const block = blocks(page).filter({ hasText: tick });
    const lastTick = async (): Promise<number> => {
      // Bounded and forgiving: this is polled, and "no block yet" is simply tick 0.
      const text = await block.first().innerText({ timeout: 2_000 }).catch(() => '');
      let max = 0;
      for (const m of text.matchAll(new RegExp(`${tick}(\\d+)`, 'g'))) max = Math.max(max, Number(m[1]));
      return max;
    };
    // ExecutionBlock.svelte: an outcome badge only renders once the execution has ended.
    const outcomeBadge = block.locator('.badge.success, .badge.exit-code, .badge.exit-unknown, .badge.cancelled');

    await demo.step('Start a long command that prints a line every half second', async () => {
      await demo.openLocal();
      await submit(page, command);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', RUNNING, { timeout: 15_000 });
      await expect.poll(lastTick, { timeout: 20_000, message: 'the command printed nothing' }).toBeGreaterThanOrEqual(3);
      await demo.caption('A long command is printing a line every 500ms.');
      await demo.pause(1500);
    }, { note: command });

    let ticksBeforeReload = 0;
    await demo.step('Reload the page while it is running', async () => {
      ticksBeforeReload = await lastTick();
      await demo.caption(`Reloading the page at tick ${ticksBeforeReload} — the command keeps running in the daemon.`);
      await demo.reloadForRestore();
    });

    await demo.step('The block is restored, and it is still running', async () => {
      await expect(block, 'the running command\'s block did not come back exactly once').toHaveCount(1, { timeout: 45_000 });
      await expect(
        fx.textarea(page),
        'the restored tab does not report a running command'
      ).toHaveAttribute('placeholder', RUNNING, { timeout: 45_000 });
      await expect(outcomeBadge, 'the restored block is marked finished while the command is running').toHaveCount(0);
      await demo.caption('After the reload: the same block, still running.');
    });

    await demo.step('Output keeps arriving in the restored block', async () => {
      const seen = await lastTick();
      await expect
        .poll(lastTick, { timeout: 30_000, message: 'no new output reached the restored block' })
        .toBeGreaterThan(Math.max(seen, ticksBeforeReload));
      await demo.caption('New lines are still arriving — past the tick the reload happened at.');
      await demo.pause(2500);
    });

    await demo.step('Ctrl+C stops it', async () => {
      // The fixtures' own cancel gesture (resetAppState): Ctrl+C from the command input.
      await fx.textarea(page).press('Control+c');
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 20_000 });
      const stoppedAt = await lastTick();
      expect(stoppedAt, 'the command ran to its end instead of being cancelled').toBeLessThan(TOTAL_TICKS);
      await demo.caption(`Ctrl+C: stopped at tick ${stoppedAt} of ${TOTAL_TICKS}.`);

      // A command that runs to completion on the same session proves the runspace is free, and
      // gives a cancelled-but-still-printing command the time to betray itself.
      const after = echoMarker('after-cancel', id);
      await fx.runCommand(page, after.command);
      await expect(fx.executionOutput(page).filter({ hasText: after.marker })).not.toHaveCount(0);
      expect(await lastTick(), 'the cancelled command kept printing').toBe(stoppedAt);
      await demo.pause(1500);
    });
  },
};
