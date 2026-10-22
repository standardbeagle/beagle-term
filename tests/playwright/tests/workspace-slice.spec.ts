import { test, expect, type Page } from '@playwright/test';
import { gotoApp } from '../fixtures';
import { installGitSocketCapture } from '../fixtures/git-capability';

/**
 * `slice:*` — a host's slice of the user's workspaces, through the GUI backend to the real local
 * daemon. The contract under test is the one a second computer relies on: a write names the version
 * it read, a stale writer is refused WITH the current row, and a workspace is discoverable only by
 * its home row.
 */
test.describe.configure({ mode: 'serial' });

type Reply = { type: string; payload: Record<string, any> };

async function call(page: Page, type: string, payload: Record<string, unknown> = {}): Promise<Reply> {
  return page.evaluate(async ({ type, payload }) => {
    const correlationId = `slice-e2e-${Date.now()}-${Math.random().toString(16).slice(2)}`;
    return new Promise<{ type: string; payload: Record<string, any> }>((resolve, reject) => {
      const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
      if (!socket || socket.readyState !== WebSocket.OPEN) { reject(new Error('backend socket not open')); return; }
      const timer = window.setTimeout(() => reject(new Error(`timed out waiting for ${type}`)), 20_000);
      const onMessage = (event: MessageEvent) => {
        const m = JSON.parse(String(event.data));
        if ((m.type !== `${type}:result` && m.type !== `${type}:error`) || m.payload?.correlationId !== correlationId) return;
        window.clearTimeout(timer);
        socket.removeEventListener('message', onMessage);
        resolve({ type: m.type, payload: m.payload });
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
    });
  }, { type, payload });
}

test.describe('workspace slice', () => {
  let page: Page;
  const ws = `e2e-ws-${Date.now()}`;

  test.beforeAll(async ({ browser }) => {
    page = await (await browser.newContext()).newPage();
    await installGitSocketCapture(page);
    await gotoApp(page);
  });

  test.afterAll(async () => page?.context().close());

  test('a host has a stable id', async () => {
    const a = await call(page, 'slice:host');
    expect(a.type).toBe('slice:host:result');
    expect(a.payload.hostId).toMatch(/^[0-9a-f]{32}$/);
    const b = await call(page, 'slice:host');
    expect(b.payload.hostId).toBe(a.payload.hostId);
  });

  test('a stale writer is refused with the current row; the home row makes a workspace discoverable', async () => {
    const created = await call(page, 'slice:put', { workspaceId: ws, key: 'home', expectedVersion: 0, value: { name: 'E2E Work' } });
    expect(created.type, JSON.stringify(created.payload)).toBe('slice:put:result');
    expect(created.payload.version).toBe(1);

    const stale = await call(page, 'slice:put', { workspaceId: ws, key: 'home', expectedVersion: 0, value: { name: 'Clobber' } });
    expect(stale.type).toBe('slice:put:error');
    expect(stale.payload.code).toBe('version-conflict');
    expect(stale.payload.currentVersion).toBe(1);
    expect(stale.payload.current.value.name).toBe('E2E Work');

    const listed = await call(page, 'slice:workspaces');
    expect(listed.payload.workspaces.find((w: any) => w.workspaceId === ws)?.name).toBe('E2E Work');

    // A workspace with only draft rows is not discoverable, but its rows are readable.
    await call(page, 'slice:put', { workspaceId: ws, key: 'draft:a.txt', expectedVersion: 0, value: { text: 'x' } });
    const rows = await call(page, 'slice:rows', { workspaceId: ws });
    expect(rows.payload.rows.map((r: any) => r.key).sort()).toEqual(['draft:a.txt', 'home']);
  });

  test('ids that could be paths are refused, and delete is version-checked', async () => {
    const bad = await call(page, 'slice:put', { workspaceId: '../escape', key: 'home', expectedVersion: 0, value: 1 });
    expect(bad.type).toBe('slice:put:error');

    const wrongVersion = await call(page, 'slice:delete', { workspaceId: ws, key: 'draft:a.txt', expectedVersion: 9 });
    expect(wrongVersion.type).toBe('slice:delete:error');
    for (const key of ['draft:a.txt', 'home']) {
      const done = await call(page, 'slice:delete', { workspaceId: ws, key, expectedVersion: 1 });
      expect(done.type, JSON.stringify(done.payload)).toBe('slice:delete:result');
    }
    const gone = await call(page, 'slice:get', { workspaceId: ws, key: 'home' });
    expect(gone.payload.found).toBe(false);
  });
});
