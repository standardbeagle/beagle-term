// e2e: linux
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
import { test, expect } from '../fixtures/shared';
import { checkSshFixturePort, checkWorkspaceServer, closeAllSessions, sshFixtureSkipReason, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';
import { EXPECTED, onRemoteHost, startAndTypeOn } from '../fixtures/typed-in-order';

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
      await expect.poll(() => got().length, { timeout: 30_000 }).toBeGreaterThanOrEqual(EXPECTED.length).catch(() => {});
      expect(got()).toBe(EXPECTED);
      await closeAllSessions();
    });
  }


  test('/tile over SSH', async ({ page }) => {
    test.setTimeout(240_000);
    test.skip(!(await checkSshFixturePort(2226)), sshFixtureSkipReason());
    test.skip(!(await checkWorkspaceServer()), 'Workspace server not deployed in SSH fixture');
    await onRemoteHost(page, 'workspace://testuser@beagle-test-ssh-ed25519');
  });
});
