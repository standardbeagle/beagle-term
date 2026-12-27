// e2e: linux and windows: the local shell's program is node on Windows
/**
 * Files and text into terminals: every content x every place a terminal can be shown x every kind of host
 * (docs/design/file-transfer.md, section 9; the parts are in fixtures/file-table.ts). WSL is file-table-wsl.spec.ts.
 */
import { writeFileSync } from 'node:fs';
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, checkSshFixturePort, closeAllSessions, sshFixtureSkipReason, waitForSession } from '../fixtures';
import { dropPaths, terminalTable } from '../fixtures/file-table';

const ssh = async () => ((await checkSshFixture()) ? null : sshFixtureSkipReason());

test.describe('files into terminals', () => {
  test.afterEach(async () => { await closeAllSessions().catch(() => {}); });

  terminalTable(test, 'this computer', '', async () => null);
  terminalTable(test, 'an SSH host', 'workspace://testuser@beagle-test-ssh-ed25519', ssh);
  terminalTable(test, 'a host behind another', 'workspace://testuser@beagle-test-ssh-behind',
    async () => (await ssh()) ?? ((await checkSshFixturePort(2224)) ? null : sshFixtureSkipReason()));

  test('files let go beside every pane are refused with a word, and the window stays', async ({ page, tempDir }) => {
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const path = tempDir.file('stray.txt');
    writeFileSync(path, 'stray');
    const before = page.url();
    for (const place of ['nav.sidebar', '.status-bar']) {
      await dropPaths(page, page.locator(place).first(), [path]);
      await expect(page.locator('.command-input textarea').first(), `${place}: the file was opened in place of the window`).toBeVisible();
      expect(page.url()).toBe(before);
    }
  });
});
