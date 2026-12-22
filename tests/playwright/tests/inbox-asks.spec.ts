/**
 * A terminal no desktop shows stops at a question, as an agent the backlog started does. The Inbox raises it with the
 * daemon's words, its button brings the terminal here, and it leaves the Inbox once the user has answered.
 *
 * No agent CLI may run here: the program is a script started by its absolute path. A backlog item is NOT used, since
 * the daemon finds `claude` / `agy` on the terminal's own PATH, where an installed one comes before any stand-in: a
 * real agent would start, and this test would answer its trust question. The Backlog's row is covered by
 * BacklogServiceTests and BacklogRpcTests (daemon) and BacklogLens.mounted.test.ts.
 */
import { randomUUID } from 'node:crypto';
import { chmodSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Page, TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { closeDockedProcesses, desktopSidebar, isWindows, resetAppState } from '../fixtures/index';
import { e2eTmpdir } from '../fixtures/temp';

const ASK = 'Use the test folder?';
const ACTIVE = '.desktop-content:not(.hidden)';

test.afterEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** Asks once over OSC 7501, waits for a line, says what it got and reports working. Returns its absolute path. */
function makeAsker(base: string, token: string): string {
  const msg = Buffer.from('use the test folder').toString('base64');
  writeFileSync(join(base, 'asker.ps1'), [
    '$e = [char]27',
    `[Console]::Out.Write("$e]7501;state=blocked:kind=permission:app=asker:msg=${msg}$e\\")`,
    `[Console]::Out.Write("STAND-IN ${token}\`r\`nUse the test folder?\`r\`n")`,
    '$answer = [Console]::In.ReadLine()',
    '[Console]::Out.Write("$e]7501;state=working:app=asker$e\\ANSWERED:$answer`r`n")',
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

test('the Inbox raises the question of a terminal no desktop shows, opens it there, and lets go once it is answered', async ({ localPage: page }, info) => {
  test.setTimeout(180_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const base = mkdtempSync(join(e2eTmpdir(), `bt-inbox-asks-${token}-`));
  await spawnUnplaced(page, makeAsker(base, token), base);

  const needs = desktopSidebar(page).locator('[data-testid="inbox-needs"]');
  await desktopSidebar(page).locator('[data-testid="rail-lenses"] [data-lens="inbox"]').click();
  const card = needs.locator('[data-kind="unplaced"]').filter({ hasText: ASK });
  await expect(card, 'the Inbox never raised the question').toHaveCount(1, { timeout: 60_000 });
  await expect(card.getByTestId('inbox-act')).toContainText('Answer in its terminal');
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
