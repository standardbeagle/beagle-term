// e2e: windows: branches on win32
/**
 * A command's terminal (SessionHostTerminal + ps-bash's HostTerminal hook): a program inside a
 * PowerShell command that writes straight to the screen runs on a real tty, shown inline in that
 * command's block — `clear && htop` and `Write-Output x; vim` are the cases this exists for.
 *
 * The command starts with a PowerShell statement so it runs IN the session (a bare program line
 * would be routed to its own PTY before the hook is ever asked). The marker is computed by the
 * program (`$((40+2))`), so the command text echoed in the block can never satisfy the assertion:
 * it appears only if `test -t 1` was true, i.e. the program really had a terminal.
 *
 * Two desktops (test-multi-desktop rule): each command's terminal shows on its own desktop only.
 * Linux daemons only — elsewhere the hook declines and the program keeps its pipes.
 */

import { test, expect } from '../fixtures/shared';
import type { Page } from '@playwright/test';
import {
  resetAppState,
  tabs,
  addDesktop,
  runCommand,
} from '../fixtures';

test.describe.configure({ mode: 'serial' });

test.skip(process.platform === 'win32', 'a command terminal is opened by Linux daemons only');

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const onTty = (n: number, tag: string) =>
  `Write-Output "pre-${tag}"; /bin/sh -c 'test -t 1 && echo "ctty-$((40+${n}))-${tag}"; exit 0'`;

/**
 * The newest visible block on the active desktop. Not `.desktop-content .xterm`: a dock or
 * background terminal from an earlier spec keeps its block mounted in a parked slot.
 */
const SCREEN_BLOCK = '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block';
const lastBlock = (page: Page) => page.locator(SCREEN_BLOCK).last();

/** The last visible block's inline terminal, read from xterm's buffer (all rows, not just the painted ones). */
function readBlockTerminal(page: Page): Promise<string> {
  return page.evaluate((selector) => {
    const blocks = document.querySelectorAll(selector);
    const xterm = blocks[blocks.length - 1]?.querySelector('.inline-pty .xterm') as
      | (HTMLElement & {
          __beagleXterm?: {
            buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } };
          };
        })
      | null;
    const buffer = xterm?.__beagleXterm?.buffer.active;
    if (!buffer) return '';
    const rows: string[] = [];
    for (let i = 0; i < buffer.length; i++) rows.push(buffer.getLine(i)?.translateToString(true) ?? '');
    return rows.join('\n').trimEnd();
  }, SCREEN_BLOCK);
}

async function expectTerminalShows(page: Page, marker: string): Promise<void> {
  await expect(lastBlock(page).locator('.inline-pty .xterm')).toBeVisible({ timeout: 20_000 });
  await expect.poll(() => readBlockTerminal(page), { timeout: 15_000 }).toContain(marker);
}

test('a program in a PowerShell command runs on the command terminal, on its own desktop only', async ({
  localPage: page,
}) => {
  // Desktop A
  await runCommand(page, onTty(2, 'A'));
  await expectTerminalShows(page, 'ctty-42-A');
  // The PowerShell half of the command still renders as ordinary output in the same block.
  await expect(lastBlock(page)).toContainText('pre-A', { timeout: 10_000 });

  // Desktop B
  await addDesktop(page, 'local');
  await runCommand(page, onTty(3, 'B'));
  await expectTerminalShows(page, 'ctty-43-B');
  expect(await readBlockTerminal(page)).not.toContain('ctty-42-A');

  // Back to A: its terminal is still there, with its own screen and nothing of B's.
  await tabs(page).nth(0).click();
  await expectTerminalShows(page, 'ctty-42-A');
  expect(await readBlockTerminal(page)).not.toContain('ctty-43-B');
});

test('two programs of one command share one terminal', async ({ localPage: page }) => {
  await runCommand(
    page,
    `Write-Output "pre-S"; /bin/sh -c 'test -t 1 && echo "first-$((1+1))"'; /bin/sh -c 'test -t 1 && echo "second-$((1+2))"'`,
  );
  await expectTerminalShows(page, 'second-3');
  const screen = await readBlockTerminal(page);
  expect(screen).toContain('first-2');
  expect(screen.indexOf('first-2')).toBeLessThan(screen.indexOf('second-3'));
  // One terminal in the block, not one per program.
  await expect(lastBlock(page).locator('.inline-pty .xterm')).toHaveCount(1);
});
