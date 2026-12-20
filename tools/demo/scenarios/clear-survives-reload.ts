import type { Scenario } from '../lib/types';
import { blocks, echoMarker, IDLE, stamp } from './_shared';

/**
 * The fix: clearing is a daemon act too. execution-actions.svelte.ts `clearTranscript` folds
 * the page AND sends `sm:mark-cleared`, because the daemon's console timeline is what
 * `sm:get-history` refills the transcript from on reload — a page-only clear came straight back.
 * The daemon draws a line and deletes nothing; the history reply names it (`clearedThroughSeq`)
 * and what ran before it opens folded (utils/console-clear.ts).
 *
 * Synchronisation is on the backend socket, not on time: the reload waits for the reply to
 * `sm:mark-cleared`, and the "it did not come back" assertion waits for the `sm:history` reply
 * the restore asks for. Without the second wait, "not there" could just mean "not restored yet".
 */
export const clearSurvivesReload: Scenario = {
  id: 'clear-survives-reload',
  title: 'Cleared terminal output stays cleared after a reload',
  summary:
    'Two commands are run, the terminal is cleared with Ctrl+L, and the page is reloaded. The ' +
    'cleared commands must not be restored from the daemon\'s history.',
  claim: 'Output cleared from the terminal does not come back when the page is reloaded.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const one = echoMarker('cleared-one', id);
    const two = echoMarker('cleared-two', id);
    // `id` is in both the command lines and the outputs, so this matches any trace of either.
    const anyTrace = blocks(page).filter({ hasText: id });

    await demo.step('Run two commands', async () => {
      await demo.openLocal();
      await fx.runCommand(page, one.command);
      await fx.runCommand(page, two.command);
      await expect(fx.executionOutput(page).filter({ hasText: one.marker })).not.toHaveCount(0);
      await expect(fx.executionOutput(page).filter({ hasText: two.marker })).not.toHaveCount(0);
      await expect(anyTrace).toHaveCount(2);
      await demo.caption('Two commands and their output are on screen.');
      await demo.pause(1500);
    });

    await demo.step('Clear the terminal with Ctrl+L', async () => {
      const mark = demo.ws.mark();
      // Terminal.svelte handles Ctrl+L on `window` for the active desktop; pressed from the
      // command input, as a user would.
      await fx.textarea(page).click();
      await page.keyboard.press('Control+l');
      await expect(blocks(page)).toHaveCount(0, { timeout: 5_000 });
      await demo.caption('Ctrl+L: the terminal is empty.');

      const reply = await demo.ws.waitFor(
        (m) => m.type === 'sm:mark-cleared:result' || m.type === 'sm:mark-cleared:error',
        { dir: 'received', since: mark, timeoutMs: 20_000 }
      ).catch(() => null);
      expect(
        reply,
        'the backend never answered sm:mark-cleared — the clear folded the page only, so a reload unfolds it'
      ).not.toBeNull();
      expect(reply!.type, `the daemon refused to mark the clear: ${JSON.stringify(reply!.payload)}`)
        .toBe('sm:mark-cleared:result');
      await demo.pause(1200);
    }, { note: 'Also waits for the daemon to acknowledge sm:mark-cleared before going on.' });

    await demo.step('Reload the page and let the restore finish', async () => {
      const mark = demo.ws.mark();
      await demo.caption('Reloading — restore will ask the daemon for this tab\'s history.');
      await demo.reloadForRestore();
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 45_000 });
      // The history reply restore renders the transcript from (desktop-restore.ts
      // `restoreTranscript`: `sm:get-history` → `sm:history`).
      await demo.ws.waitFor('sm:history', { dir: 'received', since: mark, timeoutMs: 45_000 });
    });

    await demo.step('The cleared output did not come back', async () => {
      await expect(anyTrace, 'cleared commands were restored from the daemon\'s history').toHaveCount(0);
      await demo.caption('After the reload: still empty. The cleared output did not return.');
      await demo.pause(2000);

      // New work lands in the cleared tab, and rendering it gives any late history fill one more
      // chance to show itself.
      const after = echoMarker('after-clear', stamp());
      await fx.runCommand(page, after.command);
      await expect(fx.executionOutput(page).filter({ hasText: after.marker })).not.toHaveCount(0);
      await expect(blocks(page).filter({ hasText: one.marker })).toHaveCount(0);
      await expect(blocks(page).filter({ hasText: two.marker })).toHaveCount(0);
      await demo.pause(1200);
    });
  },
};
