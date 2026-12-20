/**
 * What a user types straight after starting a program reaches it whole and in the order it was typed
 * (docs/features/focus.md rule h), however many hands it goes through on the way: the command input,
 * the focus owner while the keyboard is nowhere, the terminal before its process exists.
 *
 * A tile got it wrong every time: it takes the command input away, the keys typed then were held, and
 * the keys typed into the terminal once it was up went ahead of them. Compared character by character,
 * pastes included: a paste overtaken by a key is a different command.
 */
import fs from 'node:fs';
import path from 'node:path';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import {
  checkSshFixturePort,
  checkWorkspaceServer,
  checkWslSessionServer,
  closeAllSessions,
  getDefaultWslDistro,
  readXtermContent,
  sshFixtureSkipReason,
  textarea,
  waitForSession
} from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const PASTED = '<pasted-in-one-piece>';
const GROUPS = Array.from({ length: 60 }, (_, i) => `${String(i + 1).padStart(3, '0')}-`);
/** A paste after every sixth group. */
const pasteAfter = (i: number) => i % 6 === 5;
const EXPECTED = GROUPS.map((g, i) => g + (pasteAfter(i) ? PASTED : '')).join('');

/** Starts `command` and types on without waiting for anything. */
async function startAndTypeOn(page: Page, command: string): Promise<void> {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.evaluate((t) => navigator.clipboard.writeText(t), PASTED);
  await textarea(page).fill(command);
  await textarea(page).press('Enter');
  for (const [i, group] of GROUPS.entries()) {
    await page.keyboard.type(group, { delay: 8 });
    if (pasteAfter(i)) await page.keyboard.press('Control+V');
  }
}

test.describe('what is typed first arrives first', () => {
  for (const verb of ['/tile', '/x']) {
    test(`${verb} on this computer`, async ({ page }) => {
      test.setTimeout(90_000);
      await closeAllSessions();
      await waitForSession(page, '/?auto-session');
      const script = path.resolve(process.cwd(), 'fixtures/mock-key-recorder.cjs').replace(/\\/g, '/');
      const log = path.join(e2eTmpdir(), `typed-in-order-${Date.now()}.log`).replace(/\\/g, '/');
      await startAndTypeOn(page, `${verb} node "${script}" "${log}"`);
      // Without the terminal's own reports (focus, cursor position), which are not typing.
      const got = () => (fs.existsSync(log) ? fs.readFileSync(log, 'latin1') : '').replace(/\x1b\[[0-9;?>]*[A-Za-z~]/g, '');
      await expect.poll(() => got().length, { timeout: 30_000 }).toBeGreaterThanOrEqual(EXPECTED.length);
      expect(got()).toBe(EXPECTED);
      await closeAllSessions();
    });
  }

  /** On a remote host the hand-over takes longer. `cat` there: its terminal echoes what comes, in the order it comes. */
  async function onRemoteHost(page: Page, uri: string): Promise<void> {
    await closeAllSessions();
    await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
    await startAndTypeOn(page, '/tile cat');
    const got = async () => (await readXtermContent(page)).replace(/\s/g, '');
    await expect.poll(async () => (await got()).length, { timeout: 60_000 }).toBeGreaterThanOrEqual(EXPECTED.length);
    expect(await got()).toBe(EXPECTED);
    await closeAllSessions();
  }

  test('/tile over SSH', async ({ page }) => {
    test.setTimeout(240_000);
    test.skip(!(await checkSshFixturePort(2226)), sshFixtureSkipReason());
    test.skip(!(await checkWorkspaceServer()), 'Workspace server not deployed in SSH fixture');
    await onRemoteHost(page, 'workspace://testuser@beagle-test-ssh-ed25519');
  });

  test('/tile on WSL', async ({ page }) => {
    test.setTimeout(240_000);
    const distro = await getDefaultWslDistro();
    test.skip(!distro, 'No WSL distro');
    test.skip(!(await checkWslSessionServer()), 'No WSL session server');
    await onRemoteHost(page, `wsl://${distro}`);
  });
});
