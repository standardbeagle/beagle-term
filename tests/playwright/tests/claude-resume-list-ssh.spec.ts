// e2e: linux
/**
 * `/resume` in a /claude chat on an SSH host (docs/design/chat-threads.md, "Resuming"): that host's session server lists its
 * conversations, makes the worktrees and starts the CLIs. The journeys: fixtures/claude-resume.ts.
 */
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, closeAllSessions, runCommand, sshFixtureSkipReason, waitForSession } from '../fixtures';
import { resumeListJourneys } from '../fixtures/claude-resume';
import { containerScript } from '../fixtures/host-script';

const HOST = 'workspace://testuser@beagle-test-ssh-ed25519';
const asUser = (script: string) => containerScript('beagleterm-ssh-ed25519', 'testuser', script);
const asRoot = (script: string) => containerScript('beagleterm-ssh-ed25519', 'root', script);

let page: Page | undefined;
let up = false;

test.beforeAll(async () => {
  up = await checkSshFixture();
  if (up) asRoot('ln -sf /usr/local/share/beagle-fixtures/mock-claude.py /usr/local/bin/claude');
});
test.afterAll(() => { if (up) asRoot('rm -f /usr/local/bin/claude'); });

test.beforeEach(() => {
  test.skip(!up, sshFixtureSkipReason());
  test.setTimeout(240_000);
});
test.afterEach(async () => {
  await page?.context().close();
  page = undefined;
  if (up) await closeAllSessions();
});

test.describe('on an SSH host', () => {
  let browserPage: () => Promise<Page>;
  test.beforeEach(({ browser }) => {
    browserPage = async () => (await browser.newContext({ viewport: { width: 1400, height: 900 } })).newPage();
  });

  resumeListJourneys({
    uri: HOST,
    sh: asUser,
    projects: '"$HOME/.claude/projects"',
    async open() {
      await closeAllSessions();
      page = await browserPage();
      await waitForSession(page, `/?auto-session=${encodeURIComponent(HOST)}`);
      const dir = asUser('mktemp -d /tmp/bt-resume-XXXXXX');
      // A connect that fell back to this computer would prove nothing about the host.
      await runCommand(page, `cd '${dir}'`);
      await expect(page.locator('.desktop-content:not(.hidden) .prompt-cwd')).toHaveAttribute('title', new RegExp(`${dir}$`), { timeout: 20_000 });
      return { page, dir };
    }
  });
});
