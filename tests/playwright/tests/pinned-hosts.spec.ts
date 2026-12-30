// e2e: linux
/**
 * A configured host is listed whether or not anything is open on it (pinned-hosts.svelte.ts): a
 * connection profile marked "Always show" appears in the rail's Desktops lens (a line with Connect,
 * under "Hosts not connected") and in the connections popover — with no desktop on it,
 * no session to it, and nothing connecting it. Unpinning takes it away again.
 *
 * The host is a name that does not resolve, so a connect that should not happen would fail loudly
 * rather than quietly succeed; the spec also watches the wire to prove none was attempted.
 */
import type { Locator, Page } from '@playwright/test';
import * as path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { checkSshFixture, checkWorkspaceServer, closeAllSessions, resetAppState, waitForSession } from '../fixtures';

test.describe.configure({ mode: 'serial' });

const NAME = 'e2epinned';
const HOST = 'pinned-nowhere.invalid';

/** For a PR's pictures: `BEAGLE_E2E_SCREENS_DIR` names where to put them; unset, nothing is written. */
async function shoot(target: Locator, name: string): Promise<void> {
  const dir = process.env.BEAGLE_E2E_SCREENS_DIR;
  if (dir) await target.screenshot({ path: path.join(dir, `${name}.png`) });
}

/** The app's own backend socket, one request and its reply. */
async function request<T>(page: Page, type: string, payload: Record<string, unknown>, resultType: string): Promise<T> {
  return page.evaluate(async ({ type, payload, resultType }) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
    if (!socket) throw new Error('__beagleBackendSocket is not exposed');
    return await new Promise<any>((resolve, reject) => {
      const correlationId = `e2e-${type}-${Date.now()}-${Math.random()}`;
      const onMessage = (event: MessageEvent) => {
        try {
          const msg = JSON.parse(String(event.data)) as { type?: string; payload?: any };
          if (msg.payload?.correlationId !== correlationId) return;
          socket.removeEventListener('message', onMessage);
          if (msg.type === resultType) resolve(msg.payload);
          else reject(new Error(`${type}: ${msg.type} ${JSON.stringify(msg.payload)}`));
        } catch { /* not ours */ }
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
      setTimeout(() => { socket.removeEventListener('message', onMessage); reject(new Error(`${type} timed out`)); }, 10_000);
    });
  }, { type, payload, resultType }) as Promise<T>;
}

/** Opens "Hosts not connected" (closed at first; the shared page keeps it as an earlier test left it). */
async function openAway(page: Page): Promise<void> {
  const heading = page.locator('[data-testid="hosts-away"] .away-header');
  await expect(heading).toBeVisible({ timeout: 10_000 });
  if (await heading.getAttribute('aria-expanded', { timeout: 5_000 }) === 'false') await heading.click({ timeout: 5_000 });
}

async function removeOurProfiles(page: Page): Promise<void> {
  const list = await request<{ profiles: { id: string; name: string }[] }>(page, 'profile:list', {}, 'profile:list:result');
  for (const p of list.profiles.filter((x) => x.name === NAME)) {
    await request(page, 'profile:delete', { id: p.id }, 'profile:deleted').catch(() => undefined);
  }
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await removeOurProfiles(localPage);
  // The Desktops lens holds the "On <host>" groups.
  await localPage.locator('[data-testid="rail-lenses"] [data-lens="sessions"]').click();
});

test.afterEach(async ({ localPage }) => {
  await removeOurProfiles(localPage);
  // One test opens the SSH fixture in this shared page. resetAppState keeps the tab a page's address names, and the
  // layout is stored, so the shell stayed in front of the console for the specs after this one, on a new backend too.
  if (new URL(localPage.url()).searchParams.get('auto-session')) {
    await closeAllSessions();
    await waitForSession(localPage, '/?auto-session');
  }
  await resetAppState(localPage);
});

test('a configured host with no desktop still shows, and nothing connects it', async ({ localPage: page }) => {
  const sent: string[] = [];
  page.on('websocket', (ws) => ws.on('framesent', (f) => {
    try { sent.push(String(JSON.parse(String(f.payload)).type) + ' ' + String(f.payload)); } catch { /* not a bus frame */ }
  }));
  const desktopsBefore = await page.locator('.tab-bar .tab').count();

  const created = await request<{ profile: { id: string; connectionKey: string; uri: string; alwaysShow: boolean } }>(
    page, 'profile:create',
    { profile: { name: NAME, transportKind: 'ssh', hostname: HOST, port: 22, username: 'e2e', authMethod: 'agent', alwaysShow: true } },
    'profile:created');
  expect(created.profile.alwaysShow).toBe(true);
  expect(created.profile.uri).toContain(HOST);
  const key = created.profile.connectionKey;

  // The Desktops lens: one line under "Hosts not connected", with the act that connects it.
  await openAway(page);
  const group = page.locator(`[data-testid="host-away"][data-connection-key="${key}"]`);
  await expect(group).toBeVisible({ timeout: 10_000 });
  // The host's name is readable, not squeezed out by its act on a narrow rail.
  await expect(group.locator('.away-name')).toBeVisible();
  await expect(group.locator('.away-name')).toContainText(NAME);
  await expect(group.locator('[data-act="connect"]')).toBeEnabled();
  await shoot(page.locator('[data-testid="rail-lens-body"]'), 'pinned-host-rail');

  // The connections popover lists it too — not connected, which is not a problem the strip reports.
  await expect(page.locator('[data-testid="connection-strip"]')).not.toContainText(NAME);
  await page.locator('[data-testid="connection-strip"]').click();
  const row = page.locator(`[data-testid="connections-popover"] [data-testid="host-row"][data-connection-key="${key}"]`);
  await expect(row).toBeVisible();
  await expect(row).toHaveAttribute('data-idle', 'true');
  await expect(row).toContainText('not connected');
  await expect(row.locator('[data-act="connect"]')).toBeVisible();
  await shoot(page.locator('[data-testid="connections-popover"]'), 'pinned-host-popover');
  await page.keyboard.press('Escape');

  // No desktop was made for it, and nothing asked the host for anything.
  expect(await page.locator('.tab-bar .tab').count()).toBe(desktopsBefore);
  expect(sent.filter((s) => s.includes(HOST) && !s.startsWith('profile:'))).toEqual([]);

  // Unpinned, it goes: a host with nothing open and no pin is not listed.
  await request(page, 'profile:pin', { id: created.profile.id, alwaysShow: false }, 'profile:updated');
  await expect(group).toHaveCount(0, { timeout: 10_000 });
});

/**
 * A host configured by its address and connected by its alias has two connection keys. It is one host:
 * the rail does not call it not connected, and the popover lists it once.
 */
test('a configured host connected under another name is one host, and connected', async ({ localPage: page }) => {
  test.skip(!((await checkSshFixture()) && (await checkWorkspaceServer())), 'SSH fixture/workspace-server not available');
  test.setTimeout(240_000);
  const created = await request<{ profile: { connectionKey: string } }>(
    page, 'profile:create',
    { profile: { name: NAME, transportKind: 'ssh', hostname: '127.0.0.1', port: 2232, username: 'testuser', authMethod: 'agent', alwaysShow: true } },
    'profile:created');
  const byAddress = created.profile.connectionKey;
  const awayRow = page.locator(`[data-testid="host-away"][data-connection-key="${byAddress}"]`);
  await openAway(page);
  await expect(awayRow).toBeVisible({ timeout: 10_000 });

  await waitForSession(page, `/?auto-session=${encodeURIComponent('workspace://testuser@beagle-test-ssh')}`);
  await page.locator('[data-testid="rail-lenses"] [data-lens="sessions"]').click();
  await page.locator('[data-testid="connection-strip"]').click();
  const popover = page.locator('[data-testid="connections-popover"]');
  const live = popover.locator('[data-testid="host-row"][data-connection-key*="beagle-test-ssh"]');
  await expect(live).toHaveAttribute('data-state', 'connected', { timeout: 60_000 });
  await expect(popover.locator(`[data-testid="host-row"][data-connection-key="${byAddress}"]`)).toHaveCount(0, { timeout: 15_000 });
  await shoot(popover, 'pinned-host-one-entry');
  await page.keyboard.press('Escape');
  // The heading goes when the last host it listed connects, so it may be gone by the time it is opened.
  if (await page.locator('[data-testid="hosts-away"]').isVisible()) await openAway(page).catch(() => undefined);
  await expect(awayRow).toHaveCount(0);
});
