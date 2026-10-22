import { test, expect, type Page } from '@playwright/test';
import { gotoApp } from '../fixtures';
import { installGitSocketCapture } from '../fixtures/git-capability';

test.describe.configure({ mode: 'serial' });

type Reply = { type: string; payload: Record<string, any> };

async function call(page: Page, type: string, payload: Record<string, unknown> = {}): Promise<Reply> {
  return page.evaluate(async ({ type, payload }) => {
    const correlationId = `home-e2e-${Date.now()}-${Math.random().toString(16).slice(2)}`;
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
});
