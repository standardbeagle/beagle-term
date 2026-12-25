// e2e: linux
/**
 * Answering an agent's question from the project panel: the exact choices its menu offers, alike, none selected; only a
 * press sends one, and only while the terminal still shows the question that was pressed.
 *
 * A stand-in for `claude` (`fixtures/fake-claude-menu.js`) draws the menus and writes down every key it is given.
 * Everything after that is real: the daemon reads the screen, moves the pointer, checks, and presses Enter.
 */
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page, TestInfo } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, closeDockedProcesses, isWindows } from '../fixtures/index';

const FAKE = resolve(__dirname, '../fixtures/fake-claude-menu.js');

test.afterEach(async ({ localPage }) => {
  await localPage.emulateMedia({ colorScheme: null });
  // An open panel covers everything the reset has to click.
  const close = localPage.getByRole('button', { name: 'Close project panel' });
  if (await close.isVisible()) await close.click();
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

/** The stand-in under the name the daemon knows Claude by, started by its full path. */
function makeFake(dir: string): string {
  mkdirSync(dir, { recursive: true });
  const exe = join(dir, isWindows ? 'claude.cmd' : 'claude');
  writeFileSync(exe, isWindows ? `@echo off\r\n"${process.execPath}" "${FAKE}" "${dir}"\r\n` : `#!/bin/sh\nexec "${process.execPath}" "${FAKE}" "${dir}"\n`);
  chmodSync(exe, 0o755);
  return exe;
}

/** Starts it in `cwd` on no desktop, as the backlog starts an agent. */
async function spawnUnplaced(page: Page, command: string, cwd: string): Promise<string> {
  return page.evaluate(async ({ command, cwd }) => {
    const { desktopStore } = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const { request } = (await import('/src/lib/stores/rpc.ts' as string)) as {
      request: (t: string, p: unknown, o: unknown) => Promise<{ processId?: string; sessionId?: string }>;
    };
    const sessionManagerId = desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sessionManagerId) throw new Error('no session manager on the active desktop');
    const spawned = await request('process:spawn', { sessionManagerId, command, args: [], cwd, cols: 100, rows: 30, usePty: true },
      { resultTypes: ['process:spawned'], timeoutMs: 30_000 });
    return String(spawned.processId ?? spawned.sessionId);
  }, { command, cwd });
}

async function shoot(page: Page, info: TestInfo, name: string): Promise<void> {
  const path = info.outputPath(`${name}.png`);
  await page.screenshot({ path });
  await info.attach(name, { path, contentType: 'image/png' });
}

test('the panel offers the menu’s own choices, sends the pressed one, and nothing once the question changed', async ({ localPage: page, tempDir }, info) => {
  test.setTimeout(180_000);
  await resetAppState(page);
  const token = randomUUID().slice(0, 8);
  const repo = tempDir.file(`bt-answer-${token}`);
  execFileSync('git', ['init', '-q', repo]);
  const dir = tempDir.file('bin');
  const heard = () => (existsSync(join(dir, 'heard.txt')) ? readFileSync(join(dir, 'heard.txt'), 'utf8').trim().split('\n') : []);
  const pid = await spawnUnplaced(page, makeFake(dir), repo);

  await page.getByRole('tab', { name: /^Projects/ }).click();
  const line = page.locator('[data-testid="dock-project-line"]').filter({ hasText: repo.split(/[\\/]/).pop()! }).first();
  await expect(line).toHaveAttribute('data-state', 'needs-input', { timeout: 60_000 });
  await line.click();
  await page.getByTestId('project-menu').click();
  await page.getByTestId('open-earlier-panel').click();
  const panel = page.getByTestId('project-panel');
  const row = panel.locator(`[data-testid="project-waiting-row"][data-process-id="${pid}"]`);
  const choices = row.getByTestId('prompt-choice');
  const result = row.getByTestId('prompt-result');

  // ---- the trust question: the folder, two equal choices, none selected, the terminal as the quieter way ----
  await expect(row.getByTestId('project-ask')).toHaveText('Trust this folder?', { timeout: 30_000 });
  await expect(row.getByTestId('prompt-detail')).toContainText(repo);
  await expect(choices.locator('.title')).toHaveText(['Trust folder', "Don't trust, stop Claude"]);
  await expect(choices.nth(0)).toContainText('Yes, I trust this folder');
  await expect(choices.nth(1)).toContainText('No, exit');
  await expect(row.getByTestId('show-terminal')).toHaveText('Open its terminal');
  await expect(panel.locator('.act.primary')).toHaveCount(0);
  await expect(choices.nth(0)).toBeEnabled();
  const [yes, no] = [(await choices.nth(0).boundingBox())!, (await choices.nth(1).boundingBox())!];
  expect(Math.abs(yes.width - no.width), 'one choice is drawn bigger').toBeLessThanOrEqual(1);
  expect(Math.abs(yes.height - no.height), 'one choice is drawn bigger').toBeLessThanOrEqual(1);
  const look = (i: number) => choices.nth(i).evaluate((el) => { const s = getComputedStyle(el); return [s.backgroundColor, s.borderColor, s.color]; });
  expect(await look(0)).toEqual(await look(1));
  // Focus never lands on a choice, so no key the user meant for something else can take one.
  await expect(row.getByTestId('prompt-choices').locator(':focus')).toHaveCount(0);
  await shoot(page, info, 'answer-trust-light');
  await page.emulateMedia({ colorScheme: 'dark' });
  await shoot(page, info, 'answer-trust-dark');
  await page.emulateMedia({ colorScheme: 'light' });
  const size = page.viewportSize() ?? { width: 1280, height: 720 };
  await page.setViewportSize({ width: 620, height: 800 });
  await shoot(page, info, 'answer-trust-narrow');
  await page.setViewportSize(size);
  expect(heard(), 'something was sent before any press').toEqual([]);

  // ---- a press moves to that choice and takes it, nothing else --------------------------------------------
  await choices.nth(0).click();
  await expect.poll(heard, { timeout: 20_000 }).toEqual(['trust: Yes, I trust this folder']);

  // ---- the next question: the whole command and every choice in the program's own words and order ----------
  await expect(row.getByTestId('project-ask')).toHaveText('Do you want to proceed?', { timeout: 30_000 });
  await expect(row.getByTestId('prompt-detail')).toContainText('npm run build -- --step 0');
  await expect(choices.locator('.title')).toHaveText(['Yes', "Yes, and don't ask again for npm run build", 'No']);
  await expect(choices.nth(2)).toBeEnabled();
  await shoot(page, info, 'answer-permission-light');

  // ---- it changes between drawing and pressing: nothing is sent, and the panel says so ---------------------
  let step = 0;
  await expect(async () => {
    const drawn = String(++step);
    await expect(choices.nth(0)).toBeEnabled();
    writeFileSync(join(dir, 'step'), drawn);
    await expect.poll(() => (existsSync(join(dir, 'drawn')) ? readFileSync(join(dir, 'drawn'), 'utf8') : ''), { intervals: [10] }).toBe(drawn);
    await choices.nth(0).click();
    await expect(result).toHaveText('Nothing was sent. The question changed.', { timeout: 10_000 });
  }).toPass({ timeout: 60_000 }); // again when the panel's own refresh came in between
  expect(heard(), 'the changed question was answered').toEqual(['trust: Yes, I trust this folder']);
  await expect(row.getByTestId('prompt-detail')).toContainText(`--step ${step}`, { timeout: 15_000 });
  await shoot(page, info, 'answer-changed-light');

  // ---- the question that is there now can be answered; the row then goes -----------------------------------
  await expect(choices.nth(2)).toBeEnabled();
  await choices.nth(2).click();
  await expect.poll(heard, { timeout: 20_000 }).toEqual(['trust: Yes, I trust this folder', 'permission: No']);
  await expect(row).toHaveCount(0, { timeout: 30_000 });
});
