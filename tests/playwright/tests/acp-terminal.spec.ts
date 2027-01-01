// e2e: windows: not yet tried on Linux
import type { Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import {
  closeAllSessions,
  waitForSession,
  textarea,
  acpChat,
  acpChatHeader,
  acpChatMessages,
  acpChatInput,
} from '../fixtures';

/**
 * ACP client terminals: a command an /acp agent runs through the client (`terminal/create`) is a
 * real BeagleTerm terminal, shown live in the chat — watched, stopped, and reattached after a reload.
 *
 * The mock agent's `/term <json>` probe asks permission for an execute call, creates the terminal,
 * names it in the tool call, and waits for it to exit before reading its output; so the turn stays
 * open while the command runs, as a real agent's does. The command is Node (always present where
 * the mock runs) printing a counter, so the test reads live output and can tell new output from a
 * repaint. Runs LOCAL: the terminal is a process of the session daemon, which a reload must not end.
 *
 * Needs the mock ACP agent (backend-e2e / BEAGLE_ACP_COMMAND). That being unset skips; nothing after it may.
 */
const ACP_MOCK = process.env.BEAGLE_ACP_COMMAND;

test.describe.configure({ mode: 'serial' });

const TICK_SCRIPT = "let i=0;setInterval(()=>console.log('tick-'+(i++)),250)";
const TICKER = {
  command: 'node',
  args: ['-e', TICK_SCRIPT],
  // The permission request names exactly what the terminal runs, and shows it: the one approval covers it.
  ask: {
    title: `node -e '${TICK_SCRIPT.replaceAll("'", "'\\''")}'`,
    rawInput: { command: 'node', args: ['-e', TICK_SCRIPT] },
  },
};

// Each step also saves a screenshot under test-results/pr-shots/ for the PR.
const shot = (p: Page, name: string) =>
  acpChat(p).screenshot({ path: `test-results/pr-shots/${name}.png` }).catch(() => undefined);

function terminalBlock(page: Page) {
  return acpChat(page).getByTestId('acp-terminal');
}

/** The text of the chat's terminal block, read from its xterm buffer (the frontend's test handle). */
async function blockText(page: Page): Promise<string> {
  return page.evaluate(() => {
    const xterm = document.querySelector('[data-testid="acp-terminal"] .xterm') as
      | (HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } })
      | null;
    const buffer = xterm?.__beagleXterm?.buffer.active;
    if (!buffer) return '';
    const rows: string[] = [];
    for (let i = 0; i < buffer.length; i++) rows.push(buffer.getLine(i)?.translateToString(true) ?? '');
    return rows.join('\n');
  });
}

/** The highest tick the block shows, or -1. */
async function lastTick(page: Page): Promise<number> {
  const ticks = [...(await blockText(page)).matchAll(/tick-(\d+)/g)].map((m) => Number(m[1]));
  return ticks.length ? Math.max(...ticks) : -1;
}

test.describe('/acp client terminals', () => {
  test.skip(!ACP_MOCK, 'ACP mock not wired (set BEAGLE_ACP_COMMAND on the backend)');
  test.setTimeout(180_000);

  test("an agent's command runs as a live terminal block that a reload reattaches and Stop ends", async ({ browser }) => {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    // What the page itself reported, named in any failure below: a handler that throws leaves the
    // block on its last state with nothing else to show for it.
    const pageErrors: string[] = [];
    page.on('pageerror', (e) => pageErrors.push(String(e.stack ?? e)));
    page.on('console', (m) => { if (m.type() === 'error') pageErrors.push(m.text()); });

    try {
      await waitForSession(page, '/?auto-session');
      await textarea(page).fill('/acp');
      await textarea(page).press('Enter');
      await expect(acpChat(page), 'ACP panel did not open').toBeVisible({ timeout: 8_000 });
      await expect(acpChatHeader(page)).not.toContainText('Starting...', { timeout: 20_000 });
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 10_000 });

      await acpChatInput(page).fill('/term ' + JSON.stringify(TICKER));
      await acpChatInput(page).press('Enter');

      // The agent asks before it runs anything: the terminal goes through the permission flow.
      const allow = page.locator('.acp-layer .acp-option-btn', { hasText: /^\s*Allow/ });
      await expect(allow, 'no permission was asked before the command ran').toBeVisible({ timeout: 30_000 });
      await expect(terminalBlock(page), 'a terminal appeared before the user allowed it').toHaveCount(0);
      await shot(page, 'acp-terminal-permission');
      await allow.click();
      // The agent's approved call was the approval: the terminal is not asked about a second time.

      // A live block, running, with the command's output streaming into a real terminal.
      await expect(terminalBlock(page), 'the tool call shows no terminal block').toBeVisible({ timeout: 30_000 });
      await expect(terminalBlock(page)).toHaveAttribute('data-state', 'running');
      await expect(terminalBlock(page)).toContainText('node');
      await expect.poll(() => lastTick(page), { message: 'no live output reached the block', timeout: 20_000 })
        .toBeGreaterThan(2);
      await expect(allow, 'the approved command was asked about again').toHaveCount(0);
      await shot(page, 'acp-terminal-live');
      const before = await lastTick(page);

      // Reload: the daemon's terminal outlives the page; the chat comes back with its block reattached.
      await page.goto('/');
      await expect(acpChat(page), 'the chat did not come back after the reload').toBeVisible({ timeout: 30_000 });
      await expect(terminalBlock(page), 'the terminal block did not come back').toBeVisible({ timeout: 30_000 });
      await expect(terminalBlock(page), 'the terminal ended with the page').toHaveAttribute('data-state', 'running');
      // Still running after the reload: newer ticks than any seen before it.
      await expect.poll(() => lastTick(page), { message: 'the reattached block is not live', timeout: 20_000 })
        .toBeGreaterThan(before);
      await shot(page, 'acp-terminal-after-reload');

      // Stop is terminal/kill: the command ends, the agent reads that it ended and finishes its call.
      await terminalBlock(page).getByTestId('acp-terminal-stop').click();
      // The agent's own report first: it separates a kill that never landed from a block that missed it.
      await expect(acpChatMessages(page), 'the agent never learned the command ended')
        .toContainText(/TERMINAL: exit=/, { timeout: 15_000 });
      // Ended: the block loses its Stop (and, its call finished, folds into the turn's work line).
      await expect(acpChat(page).getByTestId('acp-terminal-stop'),
        'Stop did not end the command; page errors: ' + JSON.stringify(pageErrors.slice(-5)))
        .toHaveCount(0, { timeout: 15_000 });
      await expect(acpChat(page).locator('[data-testid="acp-terminal"][data-state="running"]')).toHaveCount(0);
      // The turn the agent held open on the command is over.
      await expect(acpChatInput(page)).toBeEnabled({ timeout: 15_000 });
      await shot(page, 'acp-terminal-stopped');
    } finally {
      await ctx.close();
    }
  });
});
