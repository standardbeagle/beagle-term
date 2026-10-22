import { test, expect, type Page } from '@playwright/test';
import { gotoApp } from '../fixtures';
import { installGitSocketCapture } from '../fixtures/git-capability';

test.describe.configure({ mode: 'serial' });

type Reply = { type: string; payload: Record<string, any> };

async function call(page: Page, type: string, payload: Record<string, unknown> = {}, ok = `${type}:result`): Promise<Reply> {
  return page.evaluate(async ({ type, payload, ok }) => {
    const correlationId = `home-e2e-${Date.now()}-${Math.random().toString(16).slice(2)}`;
    return new Promise<{ type: string; payload: Record<string, any> }>((resolve, reject) => {
      const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
      if (!socket || socket.readyState !== WebSocket.OPEN) { reject(new Error('backend socket not open')); return; }
      const timer = window.setTimeout(() => reject(new Error(`timed out waiting for ${type}`)), 20_000);
      const onMessage = (event: MessageEvent) => {
        const m = JSON.parse(String(event.data));
        if ((m.type !== ok && m.type !== `${type}:error`) || m.payload?.correlationId !== correlationId) return;
        window.clearTimeout(timer);
        socket.removeEventListener('message', onMessage);
        resolve({ type: m.type, payload: m.payload });
      };
      socket.addEventListener('message', onMessage);
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
    });
  }, { type, payload, ok });
}

test.describe('workspace home', () => {
  let page: Page;
  const ws = `e2e-home-${Date.now()}`;

  test.beforeAll(async ({ browser }) => {
    page = await (await browser.newContext()).newPage();
    await installGitSocketCapture(page);
    await gotoApp(page);
  });
  test.afterAll(async () => page?.context().close());

  test('publish writes a versioned home row; republish bumps it; open imports nothing twice', async () => {
    const first = await call(page, 'home:publish', { workspaceId: ws, name: 'E2E Home' });
    expect(first.type, JSON.stringify(first.payload)).toBe('home:publish:result');
    expect(first.payload.version).toBe(1);
    expect(first.payload.skipped.localProcesses).toBeGreaterThanOrEqual(0);

    const second = await call(page, 'home:publish', { workspaceId: ws, name: 'E2E Home' });
    expect(second.payload.version).toBe(2);

    const listed = await call(page, 'slice:workspaces');
    expect(listed.payload.workspaces.find((w: any) => w.workspaceId === ws)?.name).toBe('E2E Home');

    const opened = await call(page, 'home:open', { workspaceId: ws });
    expect(opened.type, JSON.stringify(opened.payload)).toBe('home:open:result');
    expect(opened.payload.imported).toEqual([]);
  });

  test('opening an unknown workspace is an error; bad ids are refused; cleanup', async () => {
    const none = await call(page, 'home:open', { workspaceId: `${ws}-missing` });
    expect(none.type).toBe('home:open:error');
    const bad = await call(page, 'home:publish', { workspaceId: '../x', name: 'n' });
    expect(bad.type).toBe('home:publish:error');
    const row = await call(page, 'slice:get', { workspaceId: ws, key: 'home' });
    const del = await call(page, 'slice:delete', { workspaceId: ws, key: 'home', expectedVersion: row.payload.row.version });
    expect(del.type).toBe('slice:delete:result');
  });

  test('a record written by another computer opens as a detached desktop that reattaches whole', async () => {
    const id = `e2e-remote-${Date.now()}`;
    const record = {
      version: 1, name: 'Elsewhere', exportedAt: new Date().toISOString(), skipped: { localProcesses: 0, localAttachments: 0 },
      desktops: [{
        id, name: 'From laptop', sortOrder: 0, processes: [],
        attachments: [{ id: `${id}-w`, kind: 'widget', sourceKind: 'wsl', sourceUri: 'wsl://beagle-e2e',
          payload: { repoPath: '/srv/app', kind: 'gitStatus' } }],
      }],
    };
    const put = await call(page, 'slice:put', { workspaceId: `${ws}-b`, key: 'home', expectedVersion: 0, value: record });
    expect(put.type, JSON.stringify(put.payload)).toBe('slice:put:result');

    const opened = await call(page, 'home:open', { workspaceId: `${ws}-b` });
    expect(opened.payload.imported).toEqual([id]);
    expect(opened.payload.desktops[0]).toMatchObject({ id, name: 'From laptop' });

    // Same record again: nothing new.
    const again = await call(page, 'home:open', { workspaceId: `${ws}-b` });
    expect(again.payload.imported).toEqual([]);
    expect(again.payload.alreadyPresent).toEqual([id]);

    // The backend holds it detached, with its attachment payload intact.
    const restored = await call(page, 'desktop:restore', {}, 'desktop:restored');
    const d = restored.payload.desktops.find((x: any) => x.id === id);
    expect(d.detachedAt).toBeTruthy();
    expect(d.attachments[0].payload.repoPath).toBe('/srv/app');

    const back = await call(page, 'desktop:reattach', { id }, 'desktop:reattached');
    expect(back.type, JSON.stringify(back.payload)).toBe('desktop:reattached');
    expect(back.payload.desktops[0].attachments).toHaveLength(1);

    // Clean up: the e2e database must not keep a desktop that references a host.
    const gone = await call(page, 'desktop:shutdown', { id });
    expect(gone.type, JSON.stringify(gone.payload)).toBe('desktop:shutdown:result');
    const row = await call(page, 'slice:get', { workspaceId: `${ws}-b`, key: 'home' });
    await call(page, 'slice:delete', { workspaceId: `${ws}-b`, key: 'home', expectedVersion: row.payload.row.version });
  });
});
