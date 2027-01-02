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

import { browserPanelStore, panelLabel, type BrowserLayout } from './browser-panels.svelte';

const D1 = 'desktop-1';
const D2 = 'desktop-2';
let active: string | null = D1;
let port = 50000;

/**
 * The desktop layout, as the desktop store answers it: which desktop holds each panel process, in
 * tab order. Removing a process ends its page through `forget`, as the process store does.
 */
const placed = new Map<string, string[]>();
const layoutCalls: [string, ...unknown[]][] = [];
const layout: BrowserLayout = {
  activeDesktop: () => active,
  desktopOf: (id) => [...placed].find(([, ids]) => ids.includes(id))?.[0] ?? null,
  panelIdsOn: (d) => placed.get(d) ?? [],
  add: (d, panel, opts) => {
    layoutCalls.push(['add', d, panel, opts]);
    placed.set(d, [...(placed.get(d) ?? []), panel.id]);
  },
  update: (id, change) => { layoutCalls.push(['update', id, change]); },
  remove: (id) => {
    layoutCalls.push(['remove', id]);
    for (const [d, ids] of placed) placed.set(d, ids.filter((x) => x !== id));
    browserPanelStore.forget(id);
  },
  focus: (id) => { layoutCalls.push(['focus', id]); },
  tile: (id) => { layoutCalls.push(['tile', id]); },
  dock: (id) => { layoutCalls.push(['dock', id]); }
};

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

const settle = () => new Promise((r) => setTimeout(r, 0));

function lastResult() {
  return mockSend.mock.calls.findLast(([t]) => t === 'browser:result')![1] as Record<string, unknown>;
}

// The window names itself when it asks for a proxy.
vi.stubGlobal('location', { origin: 'beagle://app' });

beforeEach(() => {
  mockSend.mockClear();
  mockRequest.mockReset();
  browserPanelStore.reset();
  handlers.clear();
  placed.clear();
  layoutCalls.length = 0;
  browserPanelStore.start(layout);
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
  it('opens a panel as a browser process on the desktop, persisted by the layout, never as an attachment', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/docs');
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual([p.id]);
    expect(browserPanelStore.get(p.id)).toBe(p);
    expect(p.proxyUrl).toBe('http://127.0.0.1:50000/docs');
    expect(layoutCalls).toEqual([['add', D1, { id: p.id, url: 'http://localhost:3000/docs', title: '' }, undefined]]);
    expect(mockSend).not.toHaveBeenCalledWith('desktop:recordAttachment', expect.anything());
  });

  it('a panel is where its process is: moved to another desktop, it answers from there', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    placed.set(D1, []);
    placed.set(D2, [p.id]);
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
    expect(browserPanelStore.panelsFor(D2).map((x) => x.id)).toEqual([p.id]);
    const { panels } = (await browserPanelStore.execute({ cmd: 'list' })) as { panels: { id: string; desktopId: string }[] };
    expect(panels).toEqual([expect.objectContaining({ id: p.id, desktopId: D2 })]);
  });

  it('keeps panels per desktop: one desktop never shows or answers for the other', async () => {
    const a = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const b = await browserPanelStore.open(D2, 'http://localhost:4000/');
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual([a.id]);
    expect(browserPanelStore.panelsFor(D2).map((x) => x.id)).toEqual([b.id]);

    active = D2;
    emit('browser:command', { correlationId: 'c1', cmd: 'list' });
    await settle();
    const { panels } = lastResult().result as { panels: { id: string; active: boolean }[] };
    expect(panels.find((x) => x.id === a.id)!.active).toBe(false);
    expect(panels.find((x) => x.id === b.id)!.active).toBe(true);

    browserPanelStore.closeDesktop([a.id]);
    expect(browserPanelStore.get(a.id)).toBeUndefined();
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
    expect(layoutCalls.at(-1)).toEqual(['update', p.id, { url: 'http://localhost:3000/next?q=1', title: 'Next' }]);

    // Nothing new: nothing written.
    layoutCalls.length = 0;
    browserPanelStore.onPageEvent(p.id, { event: 'url', url: 'http://127.0.0.1:50000/next?q=1', title: 'Next' });
    expect(layoutCalls).toEqual([]);
  });

  it('hands a navigation to another origin to that origin\'s proxy', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    browserPanelStore.onPageEvent(p.id, { event: 'navigate', url: 'https://example.com/login' });
    await settle();
    expect(p.url).toBe('https://example.com/login');
    expect(p.proxyBase).toBe('http://127.0.0.1:50001');
    expect(p.targetOrigin).toBe('https://example.com');
  });

  it('says which page led to another site, and that none did for an address the user gives', async () => {
    const asked = () => (mockRequest.mock.lastCall![1] as { from?: string }).from;
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/a');
    expect(asked()).toBeUndefined();
    // A page is where its panel loaded it, whatever it says.
    browserPanelStore.onPageEvent(p.id, { event: 'url', url: 'https://example.com/' });
    expect(p.url).toBe('http://localhost:3000/a');
    browserPanelStore.onPageEvent(p.id, { event: 'navigate', url: 'https://example.com/' });
    await settle();
    expect(asked()).toBe('http://localhost:3000');
    await browserPanelStore.navigate(p.id, 'http://localhost:3000/b');
    expect(asked()).toBeUndefined();
  });

  it('close ends the panel\'s process, and its page goes with it', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    browserPanelStore.close(p.id);
    expect(layoutCalls.at(-1)).toEqual(['remove', p.id]);
    expect(browserPanelStore.panelsFor(D1)).toEqual([]);
    expect(browserPanelStore.get(p.id)).toBeUndefined();
  });

  it('restore loads the page of a process the layout holds, once, without adding or writing anything', async () => {
    placed.set(D1, ['b-1']);
    const [first, second] = await Promise.all([
      browserPanelStore.restore('b-1', 'http://localhost:3000/x'),
      browserPanelStore.restore('b-1', 'http://localhost:3000/x')
    ]);
    expect(first?.url).toBe('http://localhost:3000/x');
    expect(second).toBe(browserPanelStore.get('b-1'));
    expect(browserPanelStore.panelsFor(D1).map((x) => x.id)).toEqual(['b-1']);
    expect(layoutCalls).toEqual([]);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('restore of an address that cannot be proxied loads nothing and removes nothing', async () => {
    placed.set(D1, ['b-1']);
    expect(await browserPanelStore.restore('b-1', 'file:///etc/passwd')).toBeNull();
    expect(browserPanelStore.get('b-1')).toBeUndefined();
    expect(layoutCalls).toEqual([]);
  });

  it('adopts a panel recorded before panels were processes: a docked process, and the old row forgotten', async () => {
    placed.set(D2, ['b-2']);
    browserPanelStore.adoptLegacy(D1, [
      { id: 'b-1', kind: 'browser', payload: { url: 'http://localhost:3000/x' } },
      { id: 'w-1', kind: 'widget', payload: {} },
      { id: 'b-2', kind: 'browser', payload: { url: 'http://localhost:4000/' } }
    ]);
    await settle();
    expect(layoutCalls).toEqual([['add', D1, { id: 'b-1', url: 'http://localhost:3000/x', title: '' }, { show: false }]]);
    expect(browserPanelStore.get('b-1')?.url).toBe('http://localhost:3000/x');
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'b-1' });
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'b-2' });
    expect(mockSend).not.toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'w-1' });
  });

  it('a modal is the window\'s presentation: it leaves the layout alone, and every other way out places it', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    layoutCalls.length = 0;
    browserPanelStore.present(p.id, 'modal');
    expect(p.modal).toBe(true);
    expect(layoutCalls).toEqual([]);
    browserPanelStore.present(p.id, 'dock');
    expect(p.modal).toBe(false);
    expect(layoutCalls).toEqual([['dock', p.id]]);
    browserPanelStore.present(p.id, 'tile');
    browserPanelStore.present(p.id, 'front');
    expect(layoutCalls.slice(1)).toEqual([['tile', p.id], ['focus', p.id]]);
  });

  it('labels a panel by its title, else its address\'s host', () => {
    expect(panelLabel('http://localhost:5173/a', '')).toBe('localhost:5173');
    expect(panelLabel('http://localhost:5173/a', '  Docs ')).toBe('Docs');
    expect(panelLabel('not a url')).toBe('not a url');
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

  it('present shows a panel the way asked, and refuses a way it does not know', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    emit('browser:command', { correlationId: 'pm', panelId: p.id, cmd: 'present', args: { as: 'modal' } });
    await settle();
    expect(lastResult()).toMatchObject({ ok: true, result: { panelId: p.id, presentation: 'modal' } });
    expect(p.modal).toBe(true);
    emit('browser:command', { correlationId: 'px', panelId: p.id, cmd: 'present', args: { as: 'sideways' } });
    await settle();
    expect(lastResult()).toMatchObject({ ok: false });
    expect(String(lastResult().error)).toContain('modal, tile, dock, front');
  });

  it('stop unsubscribes', async () => {
    const stop = browserPanelStore.start(layout);
    stop();
    emit('browser:command', { correlationId: 'c5', cmd: 'list' });
    await settle();
    expect(mockSend).not.toHaveBeenCalledWith('browser:result', expect.anything());
  });
});

describe('browser panel telemetry (browser watch)', () => {
  function telemetry() {
    return mockSend.mock.calls.filter(([t]) => t === 'browser:telemetry').map(([, p]) => p as Record<string, unknown>);
  }

  it('forwards a page batch only while the panel is watched, with real addresses and no bridge requests', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const batch = {
      event: 'telemetry',
      dropped: 2,
      events: [
        { type: 'console', level: 'log', text: 'hi' },
        { type: 'response', id: 'r1', url: 'http://127.0.0.1:50000/api?x=1', status: 200 },
        { type: 'error', message: 'boom', source: { url: 'http://127.0.0.1:50000/app.js', line: 1 } },
        'not an event'
      ]
    };
    browserPanelStore.onPageEvent(p.id, batch);
    expect(telemetry()).toEqual([]);

    const answer = (await browserPanelStore.execute({ cmd: 'watch', panelId: p.id, args: { bodies: false } })) as Record<string, unknown>;
    expect(answer).toMatchObject({ panelId: p.id, url: 'http://localhost:3000/', watching: false, loadState: 'complete' });
    browserPanelStore.onPageEvent(p.id, batch);
    const [sent] = telemetry();
    expect(sent.panelId).toBe(p.id);
    expect(sent.dropped).toBe(2);
    const events = sent.events as Record<string, unknown>[];
    expect(events).toHaveLength(3);
    expect(events[1].url).toBe('http://localhost:3000/api?x=1');
    expect((events[2].source as Record<string, unknown>).url).toBe('http://localhost:3000/app.js');

    // A renewal says the window was already reporting.
    const again = (await browserPanelStore.execute({ cmd: 'watch', panelId: p.id, args: {} })) as Record<string, unknown>;
    expect(again.watching).toBe(true);

    await browserPanelStore.execute({ cmd: 'unwatch', panelId: p.id, args: {} });
    mockSend.mockClear();
    browserPanelStore.onPageEvent(p.id, batch);
    expect(telemetry()).toEqual([]);
  });

  it('reports the load state the page last told it', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    browserPanelStore.onPageEvent(p.id, { event: 'telemetry', events: [{ type: 'load', state: 'interactive', url: 'http://127.0.0.1:50000/' }] });
    const answer = (await browserPanelStore.execute({ cmd: 'watch', panelId: p.id, args: {} })) as Record<string, unknown>;
    expect(answer.loadState).toBe('interactive');
  });

  it('a watch of a panel that does not exist says so in the words the backend maps to not-found', async () => {
    await expect(browserPanelStore.execute({ cmd: 'watch', panelId: 'browser-nope', args: {} })).rejects.toThrow(/^No browser panel/);
  });

  it('tells the page to capture bodies only when the watch asked, and again when a new document loads', async () => {
    const p = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const calls: [string, Record<string, unknown>][] = [];
    browserPanelStore.registerCaller(p.id, async (cmd, args) => {
      calls.push([cmd, args]);
      return {};
    });
    await browserPanelStore.execute({ cmd: 'watch', panelId: p.id, args: { bodies: true } });
    expect(calls).toEqual([['telemetry', { bodies: true }]]);
    browserPanelStore.onPageEvent(p.id, { event: 'ready', url: 'http://127.0.0.1:50000/next' });
    expect(calls).toEqual([['telemetry', { bodies: true }], ['telemetry', { bodies: true }]]);
    await browserPanelStore.execute({ cmd: 'unwatch', panelId: p.id, args: {} });
    expect(calls.at(-1)).toEqual(['telemetry', { bodies: false }]);
  });

  it('closing a watched panel tells its watchers once; closing its desktop says so', async () => {
    const a = await browserPanelStore.open(D1, 'http://localhost:3000/');
    const b = await browserPanelStore.open(D2, 'http://localhost:4000/');
    const c = await browserPanelStore.open(D2, 'http://localhost:5000/');
    await browserPanelStore.execute({ cmd: 'watch', panelId: a.id, args: {} });
    await browserPanelStore.execute({ cmd: 'watch', panelId: b.id, args: {} });
    mockSend.mockClear();

    browserPanelStore.close(a.id);
    browserPanelStore.close(a.id);
    browserPanelStore.closeDesktop([b.id]);
    expect(telemetry()).toEqual([
      { panelId: a.id, events: [{ type: 'closed', reason: 'panel-closed' }], dropped: 0 },
      { panelId: b.id, events: [{ type: 'closed', reason: 'desktop-closed' }], dropped: 0 }
    ]);
    expect(telemetry().some((t) => t.panelId === c.id)).toBe(false);
  });
});

describe('browser commands from a terminal (window.call with a proven caller)', () => {
  let stopPlacement: () => void = () => {};
  const reach = vi.fn();

  beforeEach(() => {
    reach.mockReset();
    // The caller's host forwards its port 5173 to local port 61000, as an SSH host would.
    reach.mockImplementation(async (url: string) => {
      const u = new URL(url);
      if (u.port !== '5173') return { url, forwarded: false, notes: [] };
      u.port = '61000';
      return { url: u.toString(), forwarded: true, notes: ['Port 5173 on the host is forwarded to local port 61000.'] };
    });
    stopPlacement = browserPanelStore.setCallerPlacement({
      // proc-on-d2 is the terminal in the tab `tab-agent` on D2.
      paneOf: (pid) => (pid === 'proc-on-d2' ? { desktopId: D2, processId: 'tab-agent' } : undefined),
      reach: (url) => reach(url)
    });
  });

  afterEach(() => stopPlacement());

  it('opens beside the caller, loads the forwarded address, and says what it loaded and what was asked', async () => {
    emit('browser:command', {
      correlationId: 'o1', cmd: 'open', callerProcessId: 'proc-on-d2',
      args: { url: 'http://localhost:5173/app', besideProcessId: 'proc-on-d2' }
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

  it('lands beside the terminal that asked, in its pane, never beside what is focused', async () => {
    emit('browser:command', {
      correlationId: 'b1', cmd: 'open', callerProcessId: 'proc-on-d2',
      args: { url: 'http://localhost:8765/', besideProcessId: 'proc-on-d2' }
    });
    await settle();
    const id = (lastResult().result as { panelId: string }).panelId;
    expect(layoutCalls.find(([op]) => op === 'add')).toEqual(['add', D2, { id, url: 'http://localhost:8765/', title: '' }, { beside: 'tab-agent' }]);
  });

  it('the daemon names the panel: a second open of it navigates that panel, wherever it is, instead of adding one', async () => {
    const decided = { besideProcessId: 'proc-on-d2', reusePanelId: 'browser-rsite' };
    emit('browser:command', { correlationId: 'o1', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/', ...decided } });
    await settle();
    expect(lastResult().result).toMatchObject({ panelId: 'browser-rsite', reused: false, desktopId: D2 });

    // The user moved it to another desktop meanwhile.
    placed.set(D2, []);
    placed.set(D1, ['browser-rsite']);
    emit('browser:command', {
      correlationId: 'o2', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/login', ...decided }
    });
    await settle();
    expect(lastResult().result).toMatchObject({ panelId: 'browser-rsite', reused: true, desktopId: D1, url: 'http://localhost:61000/login' });
    expect(layoutCalls.filter(([op]) => op === 'add')).toHaveLength(1);
    expect(browserPanelStore.get('browser-rsite')!.reload).toBe(1);

    // No panel named (--new, or another project's terminal): another panel.
    emit('browser:command', { correlationId: 'o3', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/', besideProcessId: 'proc-on-d2' } });
    await settle();
    expect(lastResult().result).toMatchObject({ reused: false });
    expect(layoutCalls.filter(([op]) => op === 'add')).toHaveLength(2);
  });

  it('the window never reuses on its own: the old same-site guess is gone', async () => {
    const other = await browserPanelStore.open(D2, 'http://localhost:5173/');
    emit('browser:command', { correlationId: 'o4', cmd: 'open', callerProcessId: 'proc-on-d2', args: { url: 'http://localhost:5173/', reuse: true, besideProcessId: 'proc-on-d2' } });
    await settle();
    expect((lastResult().result as { panelId: string }).panelId).not.toBe(other.id);
  });

  it('a named panel whose page never loaded is loaded in place, not duplicated', async () => {
    placed.set(D2, ['browser-rdown']); // the process restored, its server was down
    emit('browser:command', {
      correlationId: 'o7', cmd: 'open', callerProcessId: 'proc-on-d2',
      args: { url: 'http://localhost:5173/', reusePanelId: 'browser-rdown', besideProcessId: 'proc-on-d2' }
    });
    await settle();
    expect(lastResult().result).toMatchObject({ panelId: 'browser-rdown', reused: true });
    expect(layoutCalls.filter(([op]) => op === 'add')).toHaveLength(0);
    expect(browserPanelStore.get('browser-rdown')?.url).toBe('http://localhost:61000/');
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
    emit('browser:command', {
      correlationId: 'o5', cmd: 'open', callerProcessId: 'proc-elsewhere', args: { url: 'http://localhost:4000/', besideProcessId: 'proc-elsewhere' }
    });
    await settle();
    expect(browserPanelStore.panelsFor(D1)).toHaveLength(1);
    expect((lastResult().result as { notes: string[] }).notes).toEqual([
      'The terminal that asked is not on screen in this window: the panel was opened on the active desktop.'
    ]);

    reach.mockClear();
    emit('browser:command', { correlationId: 'o6', cmd: 'open', args: { url: 'http://localhost:5173/' } });
    await settle();
    expect(reach).not.toHaveBeenCalled();
    expect(lastResult().result).toMatchObject({ url: 'http://localhost:5173/', originalUrl: 'http://localhost:5173/', forwarded: false });
  });
});
