import type { Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { blocks, IDLE, RUNNING, stamp, submit } from './_shared';

const ROWS = 6;
const ROW_DELAY_MS = 1500;

interface Snapshot {
  firstRow: boolean;
  lastRow: boolean;
  placeholder: string;
}

/**
 * Format-Table output used to be held until the pipeline ended. The scenario does not care how
 * streaming is implemented: it fails unless the first row is on screen while the command is
 * still running and the last row has not been produced yet.
 */
export const formatTableStreaming: Scenario = {
  id: 'format-table-streaming',
  title: 'Format-Table rows appear while the pipeline is still running',
  summary:
    `A pipeline emits ${ROWS} objects ${ROW_DELAY_MS}ms apart into Format-Table. The first row ` +
    'must be visible before the pipeline finishes.',
  claim:
    'Rows piped slowly into Format-Table are rendered as they are produced: the first row is ' +
    'visible while the command is still running.',
  requires: ['local'],

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const row = (n: number) => `row-${id}-${n}`;
    // The header shows `row-<id>-$_`; only rendered rows carry a number.
    const command =
      `1..${ROWS} | ForEach-Object { Start-Sleep -Milliseconds ${ROW_DELAY_MS}; ` +
      `[pscustomobject]@{ Row = "row-${id}-$_"; N = $_ } } | Format-Table`;

    // One round trip, so the three facts describe the same instant.
    const snapshot = (): Promise<Snapshot> =>
      page.evaluate(
        ({ active, first, last }) => {
          const all = document.querySelectorAll(`${active}.execution-block`);
          const text = all[all.length - 1]?.textContent ?? '';
          const input = document.querySelector(`${active}.command-input textarea`);
          return {
            firstRow: text.includes(first),
            lastRow: text.includes(last),
            placeholder: input?.getAttribute('placeholder') ?? '',
          };
        },
        { active: ACTIVE, first: row(1), last: row(ROWS) }
      );

    await demo.step('Run a slow pipeline into Format-Table', async () => {
      await demo.openLocal();
      await submit(page, command);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', RUNNING, { timeout: 15_000 });
      await demo.caption(`${ROWS} rows, one every ${ROW_DELAY_MS / 1000}s, piped into Format-Table.`);
    }, { note: command });

    await demo.step('The first row is visible while the command is still running', async () => {
      // Stop at whichever comes first: the first row, or the end of the command.
      let decided: Snapshot | null = null;
      await expect
        .poll(async () => {
          const s = await snapshot();
          if (!decided && (s.firstRow || !RUNNING.test(s.placeholder))) decided = s;
          return decided !== null;
        }, { timeout: 60_000, intervals: [100], message: 'neither a row nor the end of the command was observed' })
        .toBe(true);

      const seen = decided as unknown as Snapshot;
      expect(seen.firstRow, 'the command ended without the first row ever being rendered').toBe(true);
      expect(
        RUNNING.test(seen.placeholder),
        'the first row only became visible after the pipeline had finished — Format-Table output was buffered, not streamed'
      ).toBe(true);
      expect(seen.lastRow, 'every row arrived at once — nothing was streamed').toBe(false);
      await demo.caption('Row 1 is on screen and the pipeline is still running.');
    }, { note: `Asserted in one DOM snapshot: ${row(1)} rendered, ${row(ROWS)} not yet, input placeholder "Running…".` });

    await demo.step('The remaining rows follow, and the command completes', async () => {
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 60_000 });
      const last = blocks(page).last();
      for (let n = 1; n <= ROWS; n++) await expect(last).toContainText(row(n));
      await demo.caption(`All ${ROWS} rows rendered; the command has finished.`);
      await demo.pause(2000);
    });
  },
};
