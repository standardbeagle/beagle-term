/**
 * A configured host is listed whether or not anything is open on it (pinned-hosts.svelte.ts): a
 * connection profile marked "Always show" appears in the rail's Sessions lens ("On <host> · not
 * connected", with Connect and New desktop) and in the connections popover — with no desktop on it,
 * no session to it, and nothing connecting it. Unpinning takes it away again.
 *
 * The host is a name that does not resolve, so a connect that should not happen would fail loudly
 * rather than quietly succeed; the spec also watches the wire to prove none was attempted.
 */
import type { Locator, Page } from '@playwright/test';
import * as path from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState } from '../fixtures';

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

async function removeOurProfiles(page: Page): Promise<void> {
  const list = await request<{ profiles: { id: string; name: string }[] }>(page, 'profile:list', {}, 'profile:list:result');
  for (const p of list.profiles.filter((x) => x.name === NAME)) {
    await request(page, 'profile:delete', { id: p.id }, 'profile:deleted').catch(() => undefined);
  }
}

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await removeOurProfiles(localPage);
  // The Sessions lens holds the "On <host>" groups.
  await localPage.locator('[data-testid="rail-lenses"] [data-lens="sessions"]').click();
});

test.afterEach(async ({ localPage }) => {
  await removeOurProfiles(localPage);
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

  // The Sessions lens: "On <host> · not connected", with the acts that open it.
  const group = page.locator(`[data-testid="not-open-host"][data-connection-key="${key}"]`);
  await expect(group).toBeVisible({ timeout: 10_000 });
  await expect(group).toHaveAttribute('data-pinned', 'true');
  // The host's name is readable, not squeezed out by its acts on a narrow rail.
  await expect(group.locator('.host-header-name')).toBeVisible();
  await expect(group.locator('.host-header-name')).toContainText(NAME);
  await expect(group.locator('[data-testid="not-open-host-note"]')).toContainText('not connected');
  await expect(group.locator('[data-act="connect"]')).toBeEnabled();
  await expect(group.locator('[data-act="new-desktop"]')).toBeEnabled();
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
