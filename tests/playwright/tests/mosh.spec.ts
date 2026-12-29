// e2e: linux
/**
 * A terminal over Mosh on a host that has nothing of ours (docs/features/mosh.md), as the user sees it: a distribution's own sshd and
 * mosh-server in a container (`beagleterm-ssh-mosh`). A sleep or a lost network is the container paused: nothing of it answers, and it goes on
 * where it was. Loss, a changed address and the protocol are tested in tests/BeagleTerm.Tests/Mosh and tests/Statewalk/models/mosh-connection.kdl.
 */
import { execFileSync } from 'node:child_process';
import { test, expect, type Page } from '@playwright/test';
import { checkSshFixturePort, closeAllSessions, desktopSidebar, gotoApp, openConnectionPicker, readXtermContent, sshFixtureSkipReason, typeInXterm } from '../fixtures';

const CONTAINER = 'beagleterm-ssh-mosh';
const HOST = 'mosh://testuser@beagle-test-ssh-mosh';
const SERVER = '/usr/bin/mosh-server';

const docker = (...args: string[]) => execFileSync('docker', args, { encoding: 'utf8', timeout: 60_000, stdio: 'pipe' });
const onHost = (script: string) => docker('exec', CONTAINER, 'sh', '-c', script);
const screen = (page: Page) => readXtermContent(page);

test.describe.configure({ mode: 'serial' });

test.beforeEach(async ({ page }) => {
  test.skip(!(await checkSshFixturePort(2233)), sshFixtureSkipReason());
  test.setTimeout(150_000);
  await gotoApp(page);
});

test.afterEach(async () => {
  try { docker('unpause', CONTAINER); } catch { /* it is not paused */ }
  try { onHost(`[ ! -e ${SERVER}.away ] || mv -f ${SERVER}.away ${SERVER}`); } catch { /* the fixture is not up */ }
  await closeAllSessions().catch(() => {});
});

async function connect(page: Page): Promise<void> {
  await openConnectionPicker(page);
  await page.getByTestId('host-box').fill(HOST);
  await expect(page.getByTestId('host-resolved')).toHaveAttribute('data-uri', /^mosh:\/\//, { timeout: 10_000 });
  await page.getByTestId('host-box').press('Enter');
}

async function connected(page: Page): Promise<void> {
  await connect(page);
  await expect.poll(() => screen(page), { timeout: 60_000 }).toContain('testuser@beagle-test-ssh-mosh');
}

test('a terminal opens, survives a silence and a reload, and says when the host was last heard from', async ({ page }) => {
  await connected(page);
  await typeInXterm(page, 'echo $((40+2))-first');
  await expect.poll(() => screen(page)).toContain('42-first');

  docker('pause', CONTAINER);
  const strip = page.getByTestId('pty-remote-link');
  await expect(strip).toContainText('was last heard from at', { timeout: 30_000 });
  await typeInXterm(page, 'echo $((40+3))-kept');
  docker('unpause', CONTAINER);
  await expect.poll(() => screen(page), { timeout: 30_000 }).toContain('43-kept');
  await expect(strip).toHaveCount(0, { timeout: 15_000 });

  // The session server holds the terminal, so a new page finds it as it was.
  await page.goto('/');
  await expect.poll(() => screen(page), { timeout: 60_000 }).toContain('43-kept');
  await typeInXterm(page, 'echo $((40+4))-after');
  await expect.poll(() => screen(page)).toContain('44-after');
  expect(onHost('pgrep -c mosh-server').trim()).toBe('1');
});

test('a password is not drawn ahead of its program', async ({ page }) => {
  await connected(page);
  await typeInXterm(page, "read -rsp 'Secret: ' s; echo; echo got-${#s}");
  await expect.poll(() => screen(page)).toMatch(/^Secret: *$/m);
  docker('pause', CONTAINER); // nothing can echo now: whatever shows was drawn here
  await typeInXterm(page, 'hunter2', false);
  await expect(page.getByTestId('typing-at-cursor').filter({ hasText: /\S/ })).toHaveCount(0);
  expect(await screen(page)).not.toContain('hunter2');
  docker('unpause', CONTAINER);
  await page.keyboard.press('Enter');
  await expect.poll(() => screen(page), { timeout: 30_000 }).toContain('got-7');
  expect(await screen(page)).not.toContain('hunter2');
});

test('without mosh-server the window says so and offers SSH', async ({ page }) => {
  onHost(`mv ${SERVER} ${SERVER}.away`);
  await connect(page);
  const card = page.getByTestId('host-setup-card');
  await expect(card).toContainText('mosh-server is not installed', { timeout: 60_000 });
  await expect(card.locator('code')).toContainText('install -y mosh');
  await expect(card.getByTestId('host-setup-ssh')).toHaveText('Connect over SSH');
});

test('where UDP does not come through the window says so and offers SSH', async ({ page }) => {
  // It names a port nothing listens on, as a firewall that drops UDP looks from here. The key is made up.
  onHost(`mv ${SERVER} ${SERVER}.away && printf '#!/bin/sh\\necho; echo "MOSH CONNECT 60010 4NeCCgvZFe2RnPgrcU1PQw"\\n' > ${SERVER} && chmod 755 ${SERVER}`);
  await connect(page);
  const card = page.getByTestId('host-setup-card');
  await expect(card).toContainText('UDP port 60010', { timeout: 60_000 });
  // The same host over SSH, on a desktop of its own.
  await card.getByTestId('host-setup-ssh').click();
  await expect(desktopSidebar(page).getByRole('treeitem', { name: /^beagle-test-ssh-mosh,/, selected: true })).toBeVisible();
  await expect(card).toBeHidden();
});
