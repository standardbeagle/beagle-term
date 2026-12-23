// e2e: windows: drives WSL
import { test, expect, type BrowserContext, type Page } from '@playwright/test';
import {
  checkSshFixture,
  checkWorkspaceServer,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  gotoApp,
  gotoAppWithConnection,
  isWindows,
} from '../fixtures';
import {
  field,
  cleanupGitRepository,
  installGitSocketCapture,
  invokeGit,
  seedGitRepository,
  type GitChannel,
} from '../fixtures/git-capability';

test.describe.configure({ mode: 'serial' });

async function representativeGitContract(page: Page, channel: GitChannel): Promise<void> {
  const cwd = await seedGitRepository(page, channel);
  // Read through the app's own debug hook. A dynamic import() of desktop.svelte.ts loads a
  // SECOND module instance with no state, so every remote channel read undefined.
  const sessionId = channel === 'local' ? undefined : await page.evaluate(() =>
    (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } })
      .__beagleDesktop?.activeSessionManagerId);
  if (channel !== 'local') {
    expect(sessionId, `${channel} session manager was not available`).toBeTruthy();
  }
  const git = <T extends Record<string, unknown>>(
    requestType: string,
    responseType: string,
    payload: Record<string, unknown> = {},
  ) => invokeGit<T>(page, requestType, responseType, {
    ...payload,
    cwd,
    ...(sessionId ? { sessionId } : {}),
  });

  const status = await git<Record<string, unknown>>('git:statusRefresh', 'git:statusRefresh:result');
  expect(status.error, `git status failed on ${channel}`).toBeFalsy();
  const raw = JSON.stringify(status).replace(/\\\\/g, '/');
  expect(raw).toContain('tracked.txt');
  expect(raw).toContain('untracked.txt');

  const staged = await git<Record<string, unknown>>('git:stage', 'git:stage:result', {
    paths: ['untracked.txt'],
  });
  expect(field<boolean>(staged, 'success'), JSON.stringify(staged)).toBe(true);
  const afterStage = await git<Record<string, unknown>>('git:statusRefresh', 'git:statusRefresh:result');
  expect(JSON.stringify(afterStage)).toContain('untracked.txt');

  const unstaged = await git<Record<string, unknown>>('git:unstage', 'git:unstage:result', {
    paths: ['untracked.txt'],
  });
  expect(field<boolean>(unstaged, 'success'), JSON.stringify(unstaged)).toBe(true);

  const traversal = await git<Record<string, unknown>>('git:stage', 'git:stage:result', {
    paths: ['../outside.txt'],
  });
  expect(field<boolean>(traversal, 'success')).not.toBe(true);
  expect(field<string>(traversal, 'error')).toBeTruthy();

  const injection = await git<Record<string, unknown>>('git:stage', 'git:stage:result', {
    paths: ['tracked.txt; git commit -m injected'],
  });
  expect(field<boolean>(injection, 'success')).not.toBe(true);
  expect(field<string>(injection, 'error')).toBeTruthy();

  const missing = await git<Record<string, unknown>>('git:commitDetail', 'git:commitDetailData', {
    hash: 'definitely-missing-ref',
  });
  expect(field<string>(missing, 'error')).toBeTruthy();
}

function channelSuite(
  channel: GitChannel,
  availability: () => Promise<{ present: boolean; uri?: string }>,
) {
  test.describe(`git capability — ${channel}`, () => {
    let context: BrowserContext | undefined;
    let page: Page;
    let fixturePresent = false;

    test.beforeAll(async ({ browser }) => {
      test.setTimeout(180_000);
      const fixture = await availability();
      fixturePresent = fixture.present;
      if (!fixturePresent) return;
      context = await browser.newContext();
      page = await context.newPage();
      await installGitSocketCapture(page);
      // Once configured, connection/capability errors deliberately escape this hook and fail.
      if (fixture.uri) await gotoAppWithConnection(page, fixture.uri);
      else await gotoApp(page);
    });

    test.afterAll(async () => context?.close());

    test('same seeded read/mutation/error/security contract', async () => {
      test.setTimeout(120_000);
      test.skip(!fixturePresent, `${channel} fixture is not configured`);
      try {
        await representativeGitContract(page, channel);
      } finally {
        await cleanupGitRepository(page, channel).catch(() => {});
      }
    });
  });
}

channelSuite('local', async () => ({ present: true }));
channelSuite('wsl', async () => {
  if (!isWindows || !(await checkWslFixture()) || !(await checkWslSessionServer())) return { present: false };
  const distro = await getDefaultWslDistro();
  return distro ? { present: true, uri: `wsl://${distro}` } : { present: false };
});
channelSuite('ssh', async () => {
  const ssh = await checkSshFixture();
  const server = ssh && await checkWorkspaceServer();
  return server
    ? { present: true, uri: 'workspace://testuser@beagle-test-ssh' }
    : { present: false };
});
