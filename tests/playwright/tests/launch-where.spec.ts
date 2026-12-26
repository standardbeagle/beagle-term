// e2e: linux and windows: sets up its programs another way there
/**
 * A program launched from the bar says where it runs, and never starts unseen in the wrong place after a failed `cd`.
 *
 * The real case: in `~/work/core/agnt` the user typed `cd ../personal/story` (a wrong path), missed the error, then
 * typed `claude` and got an agent in the wrong project. Now:
 *  - the daemon (`LaunchAfterFailedCd`) answers a line it routes to a terminal with `sm:exec:confirm` when the
 *    session's latest command was a folder change that left the shell where it was, and the bar asks
 *    "Last cd failed. Start <program> in <folder> anyway?" — Enter / Start starts it there, Escape / Cancel starts
 *    nothing and keeps the warning; without a failed cd before it, nothing is asked;
 *  - the started block's header says where it runs, "in <folder>", from the daemon's spawn record;
 *  - `/claude <dir>` starts the CLI in that folder (relative to the session's), and a folder that is not there is an
 *    error in the transcript, never a start somewhere else.
 *
 * The program is a fake written into a temp folder (a POSIX script, a .cmd on Windows): run by path it is an
 * Application, which the daemon routes to a terminal like `claude`. `/claude` runs the mock CLI the e2e backend
 * points BEAGLE_CLAUDE_PATH at; the real CLI never runs.
 */
import { chmodSync, mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, textarea, runCommand, claudeChat, chatHeader, chatMessages, closeDockedProcesses } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const isWindows = process.platform === 'win32';
const ACTIVE = '.desktop-content:not(.hidden)';
const bar = (page: Page) => page.locator(`${ACTIVE} .command-input`);
const confirm = (page: Page) => bar(page).getByTestId('launch-confirm');
const failedLine = (page: Page) => bar(page).getByTestId('command-failed');
const missing = () => `/bt-no-such-folder-${Date.now().toString(36)}`;

/** A folder holding a fake program that prints a marker and its directory, then waits. Returns the program's path. */
function makeFake(token: string): { dir: string; exe: string; name: string } {
  const dir = join(e2eTmpdir(), `beagle-launch-${token}`);
  mkdirSync(dir, { recursive: true });
  const name = `fakeprog${token}`;
  if (isWindows) {
    const exe = join(dir, `${name}.cmd`);
    writeFileSync(exe, `@echo off\r\necho launched-${token}\r\ncd\r\nping -n 600 127.0.0.1 >nul\r\n`);
    return { dir, exe, name: `${name}.cmd` };
  }
  const exe = join(dir, name);
  writeFileSync(exe, `#!/bin/sh\necho launched-${token}\npwd\nsleep 600\n`);
  chmodSync(exe, 0o755);
  return { dir, exe, name };
}

/** Types a line and presses Enter, without waiting for it to finish (a launch is a terminal that keeps running). */
async function submit(page: Page, line: string) {
  await textarea(page).fill(line);
  await textarea(page).press('Enter');
}

/** The text of the terminal block whose screen holds `marker`, or ''. */
async function terminalText(page: Page, marker: string): Promise<string> {
  return page.evaluate((m) => {
    const all = Array.from(document.querySelectorAll('.desktop-content:not(.hidden) .xterm')) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) text += (buf.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(m)) return text;
    }
    return '';
  }, marker);
}

/** The id of the execution block whose terminal shows `marker`, or ''. */
async function blockShowing(page: Page, marker: string): Promise<string> {
  return page.evaluate((m) => {
    const all = Array.from(document.querySelectorAll('.desktop-content:not(.hidden) .xterm')) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) text += (buf.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(m)) return el.closest('[data-execution-id]')?.getAttribute('data-execution-id') ?? '';
    }
    return '';
  }, marker);
}

test.describe.configure({ mode: 'serial' });

test.describe('launching a program right after a failed cd', () => {
  test.beforeEach(async ({ localPage }) => {
    await resetAppState(localPage);
  });
  test.afterEach(async ({ localPage }) => {
    await closeDockedProcesses(localPage).catch(() => {});
  });

  test('asks first; Start (Enter) launches it there and its header says where', async ({ localPage: page }) => {
    test.setTimeout(120_000);
    const token = randomUUID().slice(0, 8);
    const { dir, exe } = makeFake(token);
    // Stand in the fake's folder, so where it starts is a folder this test knows.
    await runCommand(page, `Set-Location -LiteralPath '${dir.replace(/'/g, "''")}'`);
    await runCommand(page, `cd ${missing()}`);
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'folder-change', { timeout: 10_000 });

    await submit(page, exe.replace(/\\/g, '/'));
    await expect(confirm(page), 'the bar never asked before launching').toBeVisible({ timeout: 30_000 });
    await expect(confirm(page)).toContainText(`Last cd failed. Start fakeprog${token}`);
    await expect(confirm(page)).toContainText(`beagle-launch-${token} anyway?`);
    await expect(confirm(page).getByTestId('launch-confirm-start')).toBeVisible();
    await expect(confirm(page).getByTestId('launch-confirm-cancel')).toBeVisible();
    // Nothing has started while it asks.
    expect(await terminalText(page, `launched-${token}`)).toBe('');

    // Enter is Start: the default does not block.
    await textarea(page).press('Enter');
    await expect(confirm(page)).toHaveCount(0, { timeout: 10_000 });
    await expect.poll(() => terminalText(page, `launched-${token}`), { timeout: 30_000, message: 'the program never started' })
      .toContain(`beagle-launch-${token}`);
    // The launch is the next command: the bar's warning is gone.
    await expect(failedLine(page)).toHaveCount(0, { timeout: 10_000 });
    // Its header says where it runs, in words.
    const blockId = await blockShowing(page, `launched-${token}`);
    expect(blockId, 'the launched terminal is in no block').toBeTruthy();
    const where = page.locator(`${ACTIVE} [data-execution-id="${blockId}"] [data-block-header]`).first().getByTestId('pty-where');
    await expect(where).toBeVisible({ timeout: 15_000 });
    // A long folder name is shortened from its start.
    await expect(where).toContainText(new RegExp(`^in .*${token}`));
    await expect(where).toHaveAttribute('data-path', new RegExp(`beagle-launch-${token}$`));
  });

  test('Cancel (Escape) starts nothing and keeps the warning; the next launch asks again', async ({ localPage: page }) => {
    test.setTimeout(90_000);
    const token = randomUUID().slice(0, 8);
    const { exe } = makeFake(token);
    await runCommand(page, `cd ${missing()}`);
    await expect(failedLine(page)).toBeVisible({ timeout: 10_000 });
    const blocks = page.locator(`${ACTIVE} .execution-block`);
    const before = await blocks.count();

    await submit(page, exe.replace(/\\/g, '/'));
    await expect(confirm(page)).toBeVisible({ timeout: 30_000 });
    await textarea(page).press('Escape');
    await expect(confirm(page)).toHaveCount(0, { timeout: 10_000 });
    // The pending block goes; nothing was started.
    await expect(blocks).toHaveCount(before, { timeout: 10_000 });
    expect(await terminalText(page, `launched-${token}`)).toBe('');
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'folder-change');

    // Still right after the failed cd: asked again, and the Cancel button does the same.
    await submit(page, exe.replace(/\\/g, '/'));
    await expect(confirm(page)).toBeVisible({ timeout: 30_000 });
    await confirm(page).getByTestId('launch-confirm-cancel').click();
    await expect(confirm(page)).toHaveCount(0, { timeout: 10_000 });
    await expect(blocks).toHaveCount(before, { timeout: 10_000 });
  });

  test('without a failed cd before it, a launch is never asked about', async ({ localPage: page }) => {
    test.setTimeout(90_000);
    const token = randomUUID().slice(0, 8);
    const { exe } = makeFake(token);
    // A plain failed command is not a failed cd.
    await runCommand(page, `Get-Item ${missing()}`);
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'failed', { timeout: 10_000 });

    await submit(page, exe.replace(/\\/g, '/'));
    await expect.poll(() => terminalText(page, `launched-${token}`), { timeout: 30_000, message: 'the program never started' })
      .toContain(`launched-${token}`);
    await expect(confirm(page)).toHaveCount(0);
  });
});

test.describe('/claude <dir>', () => {
  test.beforeEach(async ({ localPage }) => {
    test.skip(!process.env.BEAGLE_CLAUDE_PATH, 'BEAGLE_CLAUDE_PATH is not set — start the backend with the mock-claude fixture');
    await resetAppState(localPage);
  });

  test('starts the CLI in that folder, relative to the session, and the chat header says where', async ({ localPage: page }) => {
    test.setTimeout(120_000);
    const token = randomUUID().slice(0, 8);
    const base = join(e2eTmpdir(), `beagle-claude-dir-${token}`);
    const project = join(base, 'agnt');
    mkdirSync(project, { recursive: true });
    await runCommand(page, `Set-Location -LiteralPath '${base.replace(/'/g, "''")}'`);

    await submit(page, '/claude ./agnt');
    await expect(claudeChat(page), 'the Claude chat never opened').toBeVisible({ timeout: 15_000 });
    await expect(chatHeader(page), 'the CLI never sent its init').not.toContainText('Starting...', { timeout: 20_000 });
    const where = claudeChat(page).getByTestId('chat-where');
    await expect(where, 'the chat header never said where it runs').toContainText(/^in .*agnt$/, { timeout: 20_000 });
    await expect(where).toHaveAttribute('title', new RegExp(`beagle-claude-dir-${token}[\\\\/]agnt$`));

    // The CLI itself says so: the mock answers /pwd with its working directory.
    const input = claudeChat(page).locator('.input-area textarea');
    await expect(input).toBeEnabled({ timeout: 10_000 });
    await input.fill('/pwd');
    await input.press('Enter');
    await expect(chatMessages(page)).toContainText(new RegExp(`PWD: .*beagle-claude-dir-${token}[\\\\/]agnt`), { timeout: 20_000 });
  });

  test('a bare /claude right after a failed cd is asked about too', async ({ localPage: page }) => {
    test.setTimeout(90_000);
    await runCommand(page, `cd ${missing()}`);
    await expect(failedLine(page)).toHaveAttribute('data-failure-kind', 'folder-change', { timeout: 10_000 });
    await submit(page, '/claude');
    await expect(confirm(page)).toContainText('Last cd failed. Start claude in', { timeout: 15_000 });
    await expect(claudeChat(page)).toHaveCount(0);
    // Between an open rail and an open dock the pane can be this narrow: the question and both answers stay inside.
    const narrow = await page.addStyleTag({ content: `${ACTIVE} { max-width: 150px !important; }` });
    await expect.poll(async () => (await bar(page).boundingBox())!.width).toBeLessThanOrEqual(150);
    await expect.poll(() => bar(page).evaluate((el) => {
      const box = el.getBoundingClientRect();
      return [...el.querySelectorAll('.launch-confirm > *')].map((part) => {
        const r = part.getBoundingClientRect();
        return r.width > 20 && r.left >= box.left && r.right <= box.right;
      });
    })).toEqual([true, true, true]);
    await narrow.evaluate((el) => (el as HTMLElement).remove());
    await confirm(page).getByTestId('launch-confirm-start').click();
    await expect(claudeChat(page)).toBeVisible({ timeout: 15_000 });
    await expect(failedLine(page)).toHaveCount(0);
  });

  test('a folder that is not there is an error, and nothing starts', async ({ localPage: page }) => {
    test.setTimeout(60_000);
    const name = `./no-such-${randomUUID().slice(0, 8)}`;
    await submit(page, `/claude ${name}`);
    await expect(page.locator(`${ACTIVE} .error-message`).filter({ hasText: 'No such directory' }).last(),
      'the missing folder was never reported').toContainText(name, { timeout: 15_000 });
    await expect(claudeChat(page)).toHaveCount(0);
  });
});
