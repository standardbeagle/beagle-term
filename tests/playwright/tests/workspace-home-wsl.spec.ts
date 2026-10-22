import type { BrowserContext, Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { waitForSession, checkWslFixture, checkWslSessionServer, getDefaultWslDistro, isWindows } from '../fixtures';
import { installGitSocketCapture } from '../fixtures/git-capability';

/**
 * A desktop whose session lives on a REAL remote daemon (the dedicated WSL distro) round-trips
 * through a workspace home row: published, read back as another computer would find it (the desktop
 * ids rewritten, so none of this computer's rows can satisfy the import), imported detached, and
 * reattached with the host reference and the session key intact.
 */
test.describe.configure({ mode: 'serial' });

type Reply = { type: string; payload: Record<string, any> };

async function call(page: Page, type: string, payload: Record<string, unknown> = {}, ok = `${type}:result`): Promise<Reply> {
  return page.evaluate(async ({ type, payload, ok }) => {
    const correlationId = `home-wsl-${Date.now()}-${Math.random().toString(16).slice(2)}`;
    return new Promise<{ type: string; payload: Record<string, any> }>((resolve, reject) => {
      const socket = (window as any).__beagleBackendSocket as WebSocket | undefined;
      if (!socket || socket.readyState !== WebSocket.OPEN) { reject(new Error('backend socket not open')); return; }
      const timer = window.setTimeout(() => reject(new Error(`timed out waiting for ${type}`)), 30_000);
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

test.describe('workspace home with a live WSL desktop', () => {
  let context: BrowserContext;
  let page: Page;
  let uri: string | null = null;
  const ws = `e2e-home-wsl-${Date.now()}`;

  test.beforeAll(async ({ browser }) => {
    if (!isWindows || !(await checkWslFixture()) || !(await checkWslSessionServer())) return;
    const distro = await getDefaultWslDistro();
    if (!distro) return;
    uri = `wsl://${distro}`;
    context = await browser.newContext();
    page = await context.newPage();
    await installGitSocketCapture(page);
    await waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
  });
  test.afterAll(async () => context?.close());

  test('publish carries the WSL desktop; another computer imports it and reattaches', async () => {
    test.skip(!uri, 'WSL fixture or deployed session server not available on this machine');
    test.setTimeout(180_000);

    // Wait for the backend to have recorded a WSL process on some desktop.
    let source: any;
    await expect.poll(async () => {
      const r = await call(page, 'desktop:restore', {}, 'desktop:restored');
      source = r.payload.desktops.find((d: any) => d.processes.some((p: any) => p.sourceKind === 'wsl'));
      return !!source;
    }, { timeout: 60_000 }).toBe(true);
    const wslProcess = source.processes.find((p: any) => p.sourceKind === 'wsl');

    const published = await call(page, 'home:publish', { workspaceId: ws, name: 'WSL work' });
    expect(published.type, JSON.stringify(published.payload)).toBe('home:publish:result');
    expect(published.payload.desktops).toBeGreaterThanOrEqual(1);

    // Computer B: same record, ids this computer has never seen.
    const row = (await call(page, 'slice:get', { workspaceId: ws, key: 'home' })).payload.row;
    const suffix = `-b${Date.now()}`;
    const rename = (id: string) => `${id}${suffix}`;
    const record = row.value;
    const wsl = record.desktops.find((d: any) => d.processes.some((p: any) => p.id === wslProcess.id));
    expect(wsl, 'the WSL desktop is in the published record').toBeTruthy();
    const fromB = {
      ...record,
      desktops: [{
        ...wsl, id: rename(wsl.id),
        processes: wsl.processes.map((p: any) => ({ ...p, id: rename(p.id) })),
        attachments: (wsl.attachments ?? []).map((a: any) => ({ ...a, id: rename(a.id), ownerProcessId: a.ownerProcessId && rename(a.ownerProcessId) })),
      }],
    };
    const bWs = `${ws}-b`;
    await call(page, 'slice:put', { workspaceId: bWs, key: 'home', expectedVersion: 0, value: fromB });

    const opened = await call(page, 'home:open', { workspaceId: bWs });
    expect(opened.type, JSON.stringify(opened.payload)).toBe('home:open:result');
    expect(opened.payload.imported).toEqual([rename(wsl.id)]);

    const layout = await call(page, 'desktop:restore', {}, 'desktop:restored');
    const imported = layout.payload.desktops.find((d: any) => d.id === rename(wsl.id));
    expect(imported.detachedAt).toBeTruthy();
    const p = imported.processes.find((x: any) => x.id === rename(wslProcess.id));
    expect(p.sourceKind).toBe('wsl');
    expect(p.sourceUri).toBe(wslProcess.sourceUri);
    expect(p.sessionKey ?? null).toBe(wslProcess.sessionKey ?? null);
    expect(p.connectionProfileId ?? null).toBeNull();

    const back = await call(page, 'desktop:reattach', { id: rename(wsl.id) }, 'desktop:reattached');
    expect(back.type, JSON.stringify(back.payload)).toBe('desktop:reattached');
    expect(back.payload.desktops[0].processes.some((x: any) => x.sourceUri === wslProcess.sourceUri)).toBe(true);

    // Leave nothing of B behind in the e2e database.
    await call(page, 'desktop:shutdown', { id: rename(wsl.id) });
    for (const w of [ws, bWs]) {
      const r = await call(page, 'slice:get', { workspaceId: w, key: 'home' });
      if (r.payload.found) await call(page, 'slice:delete', { workspaceId: w, key: 'home', expectedVersion: r.payload.row.version });
    }
  });
});
