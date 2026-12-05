import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, mockRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockRequest: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (...args: unknown[]) => mockRequest(...args)
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { browserPanelStore } from './browser-panels.svelte';

const D1 = 'desktop-1';
const D2 = 'desktop-2';
let active: string | null = D1;
let port = 50000;

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

const settle = () => new Promise((r) => setTimeout(r, 0));

function lastResult() {
  return mockSend.mock.calls.findLast(([t]) => t === 'browser:result')![1] as Record<string, unknown>;
}

beforeEach(() => {
  mockSend.mockClear();
  mockRequest.mockReset();
  browserPanelStore.reset();
  handlers.clear();
  active = D1;
  port = 50000;
  // One proxy per origin, as the backend does.
  const proxies = new Map<string, number>();
  mockRequest.mockImplementation(async (_type: string, payload: { url: string }) => {
    const u = new URL(payload.url);
    if (!/^https?:$/.test(u.protocol)) {
      return { ok: false, error: new Error('Only http and https addresses can be shown in a browser panel') };
    }
    if (!proxies.has(u.origin)) proxies.set(u.origin, port++);
    return {
      ok: true,
      value: {
        proxyUrl: `http://127.0.0.1:${proxies.get(u.origin)}${u.pathname}${u.search}`,
        targetUrl: u.toString(),
        origin: u.origin
      }
    };
  });
});

describe('browser panels', () => {
  it('opens a panel on the desktop and records the address as its attachment', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/docs');
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual([p.id]);
    expect(p.proxyUrl).toBe('http://127.0.0.1:50000/docs');
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', {
      desktopId: D1, id: p.id, kind: 'browser', payload: { url: 'http://localhost:3000/docs' }
    });
  });

  it('keeps panels per desktop: one desktop never shows or answers for the other', async () => {
    const a = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const b = await browserPanelStore.open(D2, 'http://localhost:4000/');
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual([a.id]);
    expect(browserPanelStore.panelsFor(D2).map((x) => x.id)).toEqual([b.id]);

    active = D2;
    browserPanelStore.start(() => active);
    emit('browser:command', { correlationId: 'c1', cmd: 'list' });
    await settle();
    const { panels } = lastResult().result as { panels: { id: string; active: boolean }[] };
    expect(panels.find((x) => x.id === a.id)!.active).toBe(false);
    expect(panels.find((x) => x.id === b.id)!.active).toBe(true);

    browserPanelStore.closeDesktop(D1);
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
    expect(browserPanelStore.panelsFor(D2)).toHaveLength(1);
  });

  it('refuses an address that cannot be proxied and leaves no panel', async () => {
    await expect(browserPanelStore.open(D1, 'file:///etc/passwd')).rejects.toThrow('http and https');
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
  });

  it('follows the page: the address bar shows the real URL, not the proxy URL', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    mockSend.mockClear();
    browserPanelStore.onPageEvent(p.id, { event: 'url', url: 'http://127.0.0.1:50000/next?q=1', title: 'Next' });
    expect(p.url).toBe('http://localhost:3000/next?q=1');
    expect(p.title).toBe('Next');
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', expect.objectContaining({
      payload: { url: 'http://localhost:3000/next?q=1' }
    }));
  });

  it('hands a navigation to another origin to that origin\'s proxy', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    browserPanelStore.onPageEvent(p.id, { event: 'navigate', url: 'https://example.com/login' });
    await settle();
    expect(p.url).toBe('https://example.com/login');
    expect(p.proxyBase).toBe('http://127.0.0.1:50001');
    expect(p.targetOrigin).toBe('https://example.com');
  });

  it('close forgets the attachment', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    browserPanelStore.close(p.id);
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: p.id });
  });

  it('restore brings back an address without re-recording it, and skips other kinds', async () => {
    browserPanelStore.restore(D1, [
      { id: 'b-1', kind: 'browser', payload: { url: 'http://localhost:3000/x' } },
      { id: 'w-1', kind: 'widget', payload: {} },
      { id: 'b-2', kind: 'browser', payload: {} }
    ]);
    await settle();
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual(['b-1']);
    expect(mockSend).not.toHaveBeenCalledWith('desktop:recordAttachment', expect.anything());
  });

  it('reset tears down without touching what is persisted', async () => {
    await browserPanelStore.open(D1, 'http://localhost:3000/');
    mockSend.mockClear();
    browserPanelStore.reset();
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
    expect(mockSend).not.toHaveBeenCalled();
  });
});

describe('browser commands from the backend', () => {
  beforeEach(() => browserPanelStore.start(() => active));

  it('open creates a panel on the active desktop and answers with it', async () => {
    emit('browser:command', { correlationId: 'c1', cmd: 'open', args: { url: 'http://localhost:3000/' } });
    await settle();
    expect(lastResult()).toMatchObject({ correlationId: 'c1', ok: true });
    expect(browserPanelStore.panelsFor(D1)).toHaveLength(1);
  });

  it('runs a page command through the mounted panel and tags the answer with the panel id', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const caller = vi.fn().mockResolvedValue({ text: 'hello' });
    browserPanelStore.registerCaller(p.id, caller);

    emit('browser:command', { correlationId: 'c2', cmd: 'text', args: { selector: 'h1' } });
    await settle();

    expect(caller).toHaveBeenCalledWith('text', { selector: 'h1' }, undefined);
    expect(lastResult()).toMatchObject({ correlationId: 'c2', ok: true, result: { text: 'hello', panelId: p.id } });
  });

  it('answers an error when no panel is open', async () => {
    emit('browser:command', { correlationId: 'c3', cmd: 'text' });
    await settle();
    expect(lastResult()).toMatchObject({ correlationId: 'c3', ok: false });
    expect(String(lastResult().error)).toContain('open first');
  });

  it('says so when the panel is not showing (its desktop is not active)', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    emit('browser:command', { correlationId: 'c4', panelId: p.id, cmd: 'text' });
    await settle();
    expect(lastResult()).toMatchObject({ ok: false });
    expect(String(lastResult().error)).toContain('not showing');
  });

  it('never answers a command that carries no correlation id', async () => {
    emit('browser:command', { cmd: 'list' });
    emit('browser:command', { correlationId: '', cmd: 'list' });
    await settle();
    expect(mockSend).not.toHaveBeenCalledWith('browser:result', expect.anything());
  });

  it('stop unsubscribes', async () => {
    const stop = browserPanelStore.start(() => active);
    stop();
    emit('browser:command', { correlationId: 'c5', cmd: 'list' });
    await settle();
    expect(mockSend).not.toHaveBeenCalledWith('browser:result', expect.anything());
  });
});

describe('browser commands from a terminal (window.call with a proven caller)', () => {
  let stopPlacement: () => void = () => {};
  const reach = vi.fn();

  beforeEach(() => {
    browserPanelStore.start(() => active);
    reach.mockReset();
    // The caller's host forwards its port 5173 to local port 61000, as an SSH host would.
    reach.mockImplementation(async (url: string) => {
      const u = new URL(url);
      if (u.port !== '5173') return { url, forwarded: false, notes: [] };
      u.port = '61000';
      return { url: u.toString(), forwarded: true, notes: ['Port 5173 on the host is forwarded to local port 61000.'] };
    });
    stopPlacement = browserPanelStore.setCallerPlacement({
      desktopOf: (pid) => (pid === 'proc-on-d2' ? D2 : undefined),
      reach: (url) => reach(url)
    });
  });

  afterEach(() => stopPlacement());

  it('opens beside the caller, loads the forwarded address, and says what it loaded and what was asked', async () => {
    emit('browser:command', {
      correlationId: 'o1', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/app' }
    });
    await settle();
    const r = lastResult();
    expect(r).toMatchObject({ correlationId: 'o1', ok: true });
    const panel = browserPanelStore.panelsFor(D2)[0];
    expect(r.result).toEqual({
      id: panel.id, panelId: panel.id, title: '', desktopId: D2,
      url: 'http://localhost:61000/app', originalUrl: 'http://localhost:5173/app',
      reused: false, forwarded: true, notes: ['Port 5173 on the host is forwarded to local port 61000.']
    });
    expect(browserPanelStore.panelsFor(D1)).toHaveLength(0);
  });

  it('reuse: a panel already showing the site takes the page instead of a second panel', async () => {
    emit('browser:command', { correlationId: 'o1', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/' } });
    await settle();
    const first = (lastResult().result as { panelId: string }).panelId;

    emit('browser:command', {
      correlationId: 'o2', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/login', reuse: true }
    });
    await settle();
    expect(lastResult().result).toMatchObject({ panelId: first, reused: true, url: 'http://localhost:61000/login' });
    expect(browserPanelStore.panelsFor(D2)).toHaveLength(1);
    expect(browserPanelStore.panelsFor(D2)[0].reload).toBe(1);

    // Without reuse (browser open), another panel, as before.
    emit('browser:command', { correlationId: 'o3', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/' } });
    await settle();
    expect(lastResult().result).toMatchObject({ reused: false });
    expect(browserPanelStore.panelsFor(D2)).toHaveLength(2);
  });

  it('reuse never takes a panel showing another site', async () => {
    const other = await browserPanelStore.open(D2, 'http://localhost:3000/');
    emit('browser:command', { correlationId: 'o4', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/', reuse: true } });
    await settle();
    expect((lastResult().result as { panelId: string }).panelId).not.toBe(other.id);
    expect(browserPanelStore.panelsFor(D2)).toHaveLength(2);
  });

  it('navigate points a panel, by id, at a new address, forwarded for the caller', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    emit('browser:command', {
      correlationId: 'n1', cmd: 'navigate', panelId: p.id, callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/' }
    });
    await settle();
    expect(lastResult().result).toMatchObject({
      panelId: p.id, desktopId: D1, url: 'http://localhost:61000/', originalUrl: 'http://localhost:5173/', reused: true, forwarded: true
    });
  });

  it('a caller that is not on screen opens on the active desktop; no caller is never forwarded', async () => {
    emit('browser:command', { correlationId: 'o5', cmd: 'open', callerProcessId: 'proc-elsewhere', args: { url: 'http://localhost:4000/' } });
    await settle();
    expect(browserPanelStore.panelsFor(D1)).toHaveLength(1);

    reach.mockClear();
    emit('browser:command', { correlationId: 'o6', cmd: 'open', args: { url: 'http://localhost:5173/' } });
    await settle();
    expect(reach).not.toHaveBeenCalled();
    expect(lastResult().result).toMatchObject({ url: 'http://localhost:5173/', originalUrl: 'http://localhost:5173/', forwarded: false });
  });
});
