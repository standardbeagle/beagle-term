import { describe, it, expect, vi } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { desktops: [], activeDesktopId: 'd1', createPtyProcess: vi.fn(() => 'tile') } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => undefined } }));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: vi.fn(), toasts: [] } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: vi.fn() }));

import { desktopStore } from '$lib/stores/desktop.svelte';
import { tryRequest } from '$lib/stores/rpc';
import { ServeStore, hasServeEntries, runningUrl, startServe, type ServeDetection, type ServeDeps } from './serve.svelte';

const detection = (over: Partial<ServeDetection> = {}): ServeDetection => ({
  path: '/w/web', directory: '/w/web', isDirectory: true, static: null, commands: [], notes: [], ...over
});

function store() {
  let now = 1000;
  const detect = vi.fn<ServeDeps['detect']>(async () => ({ ok: true, detection: detection() }));
  const s = new ServeStore({ detect, now: () => now });
  return { s, detect, advance: (ms: number) => { now += ms; } };
}

describe('ServeStore', () => {
  it('asks once while a request is out, and reuses a fresh answer', async () => {
    const { s, detect, advance } = store();
    const a = s.ensure('sm', '/w/web');
    const b = s.ensure('sm', '/w/web');
    expect(s.get('sm', '/w/web')).toEqual({ status: 'loading' });
    await Promise.all([a, b]);
    expect(detect).toHaveBeenCalledTimes(1);
    expect(s.get('sm', '/w/web')?.status).toBe('ready');

    await s.ensure('sm', '/w/web');
    expect(detect).toHaveBeenCalledTimes(1);
    advance(5000);
    await s.ensure('sm', '/w/web');
    expect(detect).toHaveBeenCalledTimes(2);
  });

  it('a max age of zero always asks again (a menu opening must see what runs now)', async () => {
    const { s, detect } = store();
    await s.ensure('sm', '/w/web');
    await s.ensure('sm', '/w/web', 0);
    expect(detect).toHaveBeenCalledTimes(2);
  });

  it('keeps an error as an answer, and asks nothing without a session or a path', async () => {
    const { s, detect } = store();
    detect.mockResolvedValueOnce({ ok: false, error: 'too old' });
    await s.ensure('sm', '/x');
    expect(s.get('sm', '/x')).toMatchObject({ status: 'error', error: 'too old' });
    await s.ensure(undefined, '/x');
    await s.ensure('sm', '');
    expect(detect).toHaveBeenCalledTimes(1);
  });

  it('invalidate forgets the answer', async () => {
    const { s } = store();
    await s.ensure('sm', '/w/web');
    s.invalidate('sm', '/w/web');
    expect(s.get('sm', '/w/web')).toBeUndefined();
  });
});

describe('hasServeEntries', () => {
  it('is true for a static server or any command, false otherwise', () => {
    const stat = { id: 'static', label: 's', command: null, args: [], display: '', title: '' };
    expect(hasServeEntries({ status: 'ready', at: 0, detection: detection({ static: stat }) })).toBe(true);
    expect(hasServeEntries({ status: 'ready', at: 0, detection: detection() })).toBe(false);
    expect(hasServeEntries({ status: 'loading' })).toBe(false);
    expect(hasServeEntries(undefined)).toBe(false);
  });
});

describe('runningUrl', () => {
  const running = { processId: 'p', ports: [40111] };
  it('a static server serves its page on its own port', () => {
    const stat = { id: 'static', label: 's', command: 'python3', args: [], display: '', title: '', running };
    const page = detection({ path: '/w/web/my page.html', isDirectory: false, static: stat });
    expect(runningUrl(page, stat)).toBe('http://127.0.0.1:40111/my%20page.html');
    expect(runningUrl(detection({ static: stat }), stat)).toBe('http://127.0.0.1:40111/');
  });
  it('a command serves on the first port it listens on, and none without one', () => {
    const cmd = { id: 'package.json:dev', label: 'dev', command: 'pnpm', args: ['dev'], display: 'pnpm dev', title: '' };
    expect(runningUrl(detection(), { ...cmd, running })).toBe('http://localhost:40111/');
    expect(runningUrl(detection(), { ...cmd, running: { processId: 'p', ports: [] } })).toBeNull();
  });
});

describe('startServe', () => {
  it('asks that the server be run again after the session server went', () => {
    vi.mocked(tryRequest).mockResolvedValue({ ok: true, value: { listening: false, ports: [] } } as never);
    const entry = { id: 'package.json:dev', label: 'dev', command: 'pnpm', args: ['dev'], display: 'pnpm dev', title: 'dev' };
    expect(startServe('sm', detection({ commands: [entry] }), entry)).toBe('tile');
    expect(desktopStore.createPtyProcess).toHaveBeenCalledWith('d1', 'pnpm', ['dev'], undefined,
      expect.objectContaining({ rerun: true, cwd: '/w/web' }));
  });
});
