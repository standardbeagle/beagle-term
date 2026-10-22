import { test, expect } from '../fixtures/shared';
import { textarea } from '../fixtures';

/**
 * `/workspace open <id> --reattach` typed in a terminal: the record is read from the host this
 * terminal is on, its desktops imported, and each reattached as a tab.
 */
test.describe.configure({ mode: 'serial' });

test('/workspace open --reattach brings an imported desktop back as a tab', async ({ localPage: page }) => {
  const stamp = Date.now();
  const ws = `e2e-cmd-${stamp}`;
  const name = `From laptop ${stamp}`;
  const id = `e2e-cmd-desktop-${stamp}`;

  const put = await page.evaluate(async ({ ws, name, id }) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket;
    const correlationId = `cmd-${Math.random().toString(16).slice(2)}`;
    return new Promise<any>((resolve, reject) => {
      const t = setTimeout(() => reject(new Error('timeout')), 20_000);
      socket.addEventListener('message', function on(e) {
        const m = JSON.parse(String(e.data));
        if (m.payload?.correlationId !== correlationId) return;
        clearTimeout(t); socket.removeEventListener('message', on); resolve(m);
      });
      socket.send(JSON.stringify({ type: 'slice:put', payload: {
        correlationId, workspaceId: ws, key: 'home', expectedVersion: 0,
        value: { version: 1, name: 'cmd', desktops: [{ id, name, sortOrder: 0, processes: [],
          attachments: [{ id: `${id}-w`, kind: 'widget', sourceKind: 'wsl', sourceUri: 'wsl://x', payload: { repoPath: '/srv' } }] }] },
      } }));
    });
  }, { ws, name, id });
  expect(put.type, JSON.stringify(put.payload)).toBe('slice:put:result');

  const ta = textarea(page);
  await ta.fill(`/workspace open ${ws} --reattach`);
  await ta.press('Enter');

  await expect(page.locator('.tab-bar .tab, nav.sidebar').filter({ hasText: name }).first()).toBeVisible({ timeout: 30_000 });

  // The e2e database must not keep a desktop that references a host: shut it down and drop the row.
  await page.evaluate(async ({ ws, id }) => {
    const socket = (window as any).__beagleBackendSocket as WebSocket;
    const ask = (type: string, payload: Record<string, unknown>) => new Promise<any>((resolve) => {
      const correlationId = `cl-${Math.random().toString(16).slice(2)}`;
      const t = setTimeout(() => resolve(null), 20_000);
      socket.addEventListener('message', function on(e) {
        const m = JSON.parse(String(e.data));
        if (m.payload?.correlationId !== correlationId) return;
        clearTimeout(t); socket.removeEventListener('message', on); resolve(m);
      });
      socket.send(JSON.stringify({ type, payload: { ...payload, correlationId } }));
    });
    await ask('desktop:shutdown', { id });
    await ask('slice:delete', { workspaceId: ws, key: 'home', expectedVersion: 1 });
  }, { ws, id });
});
