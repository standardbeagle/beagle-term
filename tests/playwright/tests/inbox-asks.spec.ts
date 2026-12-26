// e2e: linux and windows: starts a .cmd program there
/**
 * A terminal no desktop shows stops at a question, as an agent the backlog started does. The Inbox raises it with the
 * daemon's words, its button brings the terminal here, and it leaves the Inbox once the user has answered.
 *
 * No agent CLI may run here: the program is a script started by its absolute path. A backlog item is NOT used, since
 * the daemon finds `claude` / `agy` on the terminal's own PATH, where an installed one comes before any stand-in: a
 * real agent would start, and this test would answer its trust question. The Backlog's row is covered by
 * BacklogServiceTests and BacklogRpcTests (daemon) and work-lists.mounted.svelte.test.ts.
 */
import { randomUUID } from 'node:crypto';
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page, TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, desktopSidebar, isWindows, resetAppState } from '../fixtures/index';

const ASK = 'Use the test folder?';
const ACTIVE = '.desktop-content:not(.hidden)';

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** Asks once over OSC 7501, waits for a line, says what it got and reports working (`again`: then asks the same thing a second time). Returns its absolute path. */
function makeAsker(base: string, token: string, again = false): string {
  const msg = Buffer.from('use the test folder').toString('base64');
  writeFileSync(join(base, 'asker.ps1'), [
    '$e = [char]27',
    `[Console]::Out.Write("$e]7501;state=blocked:kind=permission:app=asker:msg=${msg}$e\\")`,
    `[Console]::Out.Write("STAND-IN ${token}\`r\`nUse the test folder?\`r\`n")`,
    '$answer = [Console]::In.ReadLine()',
    '[Console]::Out.Write("$e]7501;state=working:app=asker$e\\ANSWERED:$answer`r`n")',
    ...(again ? ['Start-Sleep -Seconds 4', `[Console]::Out.Write("$e]7501;state=blocked:kind=permission:app=asker:msg=${msg}$e\\")`] : []),
    'Start-Sleep -Seconds 600'
  ].join('\n'), 'utf8');
  const exe = join(base, isWindows ? 'asker.cmd' : 'asker');
  writeFileSync(exe, isWindows
    ? '@echo off\r\npwsh -NoLogo -NoProfile -File "%~dp0asker.ps1"\r\n'
    : '#!/bin/sh\nexec pwsh -NoLogo -NoProfile -File "$(dirname "$0")/asker.ps1"\n');
  if (!isWindows) chmodSync(exe, 0o755);
  return exe;
}

/** Starts `command` over the page's bus and records it on no desktop. */
async function spawnUnplaced(page: Page, command: string, cwd: string): Promise<string> {
  return page.evaluate(async ({ command, cwd }) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const rpc = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    const sm = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sm) throw new Error('no session manager on the active desktop');
    const correlationId = crypto.randomUUID();
    return await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('process:spawned never came')); }, 30_000);
      const off = rpc.on('process:spawned', (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer);
        off();
        resolve(String(p.processId ?? p.sessionId));
      });
      rpc.send('process:spawn', { sessionManagerId: sm, command, args: [], cwd, cols: 100, rows: 30, correlationId, usePty: true });
    });
  }, { command, cwd });
}

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
}

test('the Inbox raises the question of a terminal no desktop shows, opens it there, and lets go once it is answered', async ({ localPage: page, tempDir }, info) => {
  test.setTimeout(180_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const base = tempDir.file(`bt-inbox-asks-${token}`);
  mkdirSync(base);
  await spawnUnplaced(page, makeAsker(base, token), base);

  const needs = desktopSidebar(page).locator('[data-testid="inbox-needs"]');
  await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
  const card = needs.locator('[data-kind="unplaced"]').filter({ hasText: ASK });
  await expect(card, 'the Inbox never raised the question').toHaveCount(1, { timeout: 60_000 });
  await expect(card.getByTestId('inbox-act')).toContainText('Open its terminal');
  // Where it is stands in the text column, on one line.
  const place = card.getByText('not on a desktop', { exact: true });
  const [placeBox, askBox] = await Promise.all([place.boundingBox(), card.getByTestId('inbox-ask').boundingBox()]);
  expect(placeBox!.height).toBeLessThan(24);
  expect(placeBox!.x).toBeGreaterThanOrEqual(askBox!.x - 1);
  await shoot(page, info, 'inbox-card-asks');

  await card.getByTestId('inbox-act').click();
  const terminal = page.locator(`${ACTIVE} .xterm`).filter({ hasText: `STAND-IN ${token}` });
  await expect(terminal, 'the terminal never came on screen').toHaveCount(1, { timeout: 30_000 });
  await expect(terminal, 'the window answered').not.toContainText('ANSWERED');
  await shoot(page, info, 'terminal-from-the-inbox');

  // Typed only into the stand-in, which the locator above names by this run's token.
  // The button leaves the keyboard in it: no click first, and nothing typed anywhere else.
  await expect(terminal.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 10_000 });
  await page.keyboard.type('yes');
  await page.keyboard.press('Enter');
  await expect(terminal).toContainText('ANSWERED:yes', { timeout: 15_000 });
  await expect(needs.filter({ hasText: ASK })).toHaveCount(0, { timeout: 30_000 });
});

test('an entry is cleared without answering it, stays cleared, and its terminal can be ignored and taken back', async ({ localPage: page, tempDir }, info) => {
  test.setTimeout(240_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const base = tempDir.file(`bt-inbox-clear-${token}`);
  mkdirSync(base);
  const processId = await spawnUnplaced(page, makeAsker(base, token, true), base);

  const inbox = desktopSidebar(page);
  const lens = inbox.locator('[data-testid="rail-lenses"] [data-lens="inbox"]');
  const cards = inbox.locator('[data-testid="inbox-needs"] [data-kind="unplaced"]').filter({ hasText: ASK });
  await lens.click();
  await expect(cards).toHaveCount(1, { timeout: 60_000 });
  // The controls are on the card and on the section's heading, with nothing to open first.
  await expect(cards.getByTestId('inbox-clear')).toBeVisible();
  await expect(cards.getByTestId('inbox-ignore')).toBeVisible();
  await expect(inbox.getByTestId('inbox-clear-all')).toBeVisible();
  // The list's filter button is pinned over this line: it must not cover the control.
  const [clearAllBox, filterBox] = await Promise.all([
    inbox.getByTestId('inbox-clear-all').boundingBox(), page.getByTestId('rail-filter-button').boundingBox()]);
  expect(clearAllBox!.x + clearAllBox!.width, 'Clear all ends before the filter button').toBeLessThanOrEqual(filterBox!.x);
  await shoot(page, info, 'needs-you-controls');

  await cards.getByTestId('inbox-clear').click();
  await expect(cards).toHaveCount(0, { timeout: 15_000 });
  await page.reload();
  await lens.click();
  await expect(inbox.getByTestId('inbox-lens')).toBeVisible({ timeout: 30_000 });
  // Listed again by its daemon, still waiting, and still cleared.
  await expect.poll(() => attentionOf(page, processId), { timeout: 45_000 }).toMatchObject({ cleared: true, ignored: false });
  await expect(cards).toHaveCount(0);
  await shoot(page, info, 'needs-you-cleared');

  // Answered in its terminal, it asks the same thing again: a new ask, so it shows.
  await page.evaluate(async (id) => {
    const m = (await import('/src/lib/stores/show-terminal.ts' as string)) as { showTerminal(id: string): Promise<unknown> };
    await m.showTerminal(id);
  }, processId);
  const terminal = page.locator(`${ACTIVE} .xterm`).filter({ hasText: `STAND-IN ${token}` });
  await expect(terminal).toHaveCount(1, { timeout: 30_000 });
  await expect(terminal, 'clearing answered it').not.toContainText('ANSWERED');
  await expect(terminal.locator('.xterm-helper-textarea')).toBeFocused({ timeout: 10_000 });
  await page.keyboard.type('yes');
  await page.keyboard.press('Enter');
  await expect(terminal).toContainText('ANSWERED:yes', { timeout: 15_000 });
  const entry = inbox.locator('[data-testid="inbox-needs"] li').filter({ hasText: ASK });
  await expect(entry, 'the new ask never showed').toHaveCount(1, { timeout: 45_000 });

  await entry.getByTestId('inbox-ignore').click();
  await expect(entry).toHaveCount(0, { timeout: 15_000 });
  const ignored = inbox.getByTestId('inbox-ignored');
  await expect(ignored.getByRole('listitem')).toHaveCount(1, { timeout: 15_000 });
  await shoot(page, info, 'needs-you-ignored');
  await ignored.getByTestId('inbox-unignore').click();
  await expect(entry).toHaveCount(1, { timeout: 15_000 });
  await expect(ignored).toHaveCount(0);

  await inbox.getByTestId('inbox-clear-all').click();
  await expect(entry).toHaveCount(0, { timeout: 15_000 });
  await expect.poll(() => attentionOf(page, processId), { timeout: 15_000 }).toMatchObject({ cleared: true, ignored: false });
});

/** What the terminal's own daemon says was put away of its ask, on a desktop or on none. */
async function attentionOf(page: Page, processId: string): Promise<unknown> {
  return page.evaluate(async (id) => {
    const { tryRequest } = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(type: string, payload: unknown): Promise<{ ok: boolean; value?: { processes?: Array<{ processId: string; attention?: unknown }> } }>;
    };
    const listed = await tryRequest('process:listActivity', {});
    return listed.value?.processes?.find((p) => p.processId === id)?.attention ?? null;
  }, processId);
}
