/**
 * A browser panel is a `browser` desktop process: the desktop store places it (a pane beside what is
 * in front, docked, moved), persists it as a row whose command is its address, restores it from that
 * row, and closing it ends its page without asking any session manager for anything.
 */
import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend, mockRequest, mockDisconnect } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockRequest: vi.fn(),
  mockDisconnect: vi.fn(() => Promise.resolve({ retained: false }))
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('$lib/stores/rpc', async (importOriginal) => ({
  ...(await importOriginal<typeof import('$lib/stores/rpc')>()),
  tryRequest: (...args: unknown[]) => mockRequest(...args),
  request: vi.fn(() => new Promise(() => {}))
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    getSessionManager: () => undefined,
    createSessionManager: vi.fn(() => new Promise(() => {})),
    reconnect: vi.fn(),
    disconnect: (...args: unknown[]) => mockDisconnect(...(args as []))
  }
}));

import { desktopStore } from './desktop.svelte';
import { dockStore } from './dock.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { leaves } from '$lib/utils/pane-layout';

const settle = () => new Promise((r) => setTimeout(r, 0));

function layoutCalls(type: string): Record<string, unknown>[] {
  return mockRequest.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

function seed(processes: Record<string, unknown>[]) {
  handlers.get('desktop:restored')?.forEach((h) => h({
    desktops: [
      { id: 'd1', name: 'One', sortOrder: 0, isActive: true, processes },
      { id: 'd2', name: 'Two', sortOrder: 1, isActive: false, processes: [] }
    ]
  }));
}

const shell = { id: 'ps', name: 'PowerShell', type: 'powershell', command: 'pwsh', isForeground: true };
const d1 = () => desktopStore.desktops.find((d) => d.id === 'd1')!;
const d2 = () => desktopStore.desktops.find((d) => d.id === 'd2')!;

// The window names itself when it asks for a proxy.
vi.stubGlobal('location', { origin: 'beagle://app' });

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  mockDisconnect.mockClear();
  mockRequest.mockReset();
  mockRequest.mockImplementation(async (type: string, payload: { url?: string }) => {
    if (type !== 'browser:proxy') return { ok: true, value: {} };
    const u = new URL(payload.url!);
    if (!/^https?:$/.test(u.protocol)) return { ok: false, error: new Error('Only http and https') };
    return { ok: true, value: { proxyUrl: `http://127.0.0.1:50000${u.pathname}`, targetUrl: u.toString(), origin: u.origin } };
  });
  desktopStore.cleanup();
  browserPanelStore.reset();
  desktopStore.initialize();
});

describe('a browser panel is a desktop process', () => {
  it('opens as a pane beside what is in front, which keeps the keyboard, persisted with its address', async () => {
    seed([shell]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');

    const row = d1().processes.find((p) => p.id === panel.id)!;
    expect(row).toMatchObject({ type: 'browser', command: 'http://localhost:5173/', name: 'localhost:5173' });
    expect(d1().foregroundProcessId).toBe('ps');
    expect(desktopStore.visiblePaneLayout('d1')).not.toBeNull();
    expect(layoutCalls('desktop:addProcess')).toContainEqual(expect.objectContaining({
      desktopId: 'd1', process: expect.objectContaining({ id: panel.id, type: 'browser', command: 'http://localhost:5173/' })
    }));
    expect(browserPanelStore.panelsFor('d1').map((p) => p.id)).toEqual([panel.id]);
  });

  it('on an empty desktop it is simply in front', async () => {
    seed([]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');
    expect(d1().foregroundProcessId).toBe(panel.id);
  });

  it('a navigation and a title are written to its row', async () => {
    seed([shell]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');
    browserPanelStore.onPageEvent(panel.id, { event: 'url', url: 'http://127.0.0.1:50000/docs', title: 'Docs' });
    expect(d1().processes.find((p) => p.id === panel.id)).toMatchObject({ command: 'http://localhost:5173/docs', name: 'Docs' });
    expect(layoutCalls('desktop:updateProcess').at(-1)).toMatchObject({
      processId: panel.id, command: 'http://localhost:5173/docs', name: 'Docs'
    });
  });

  it('a page title longer than a name is cut, so the address beside it is kept', async () => {
    seed([shell]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');
    browserPanelStore.onPageEvent(panel.id, { event: 'url', url: 'http://127.0.0.1:50000/docs', title: 'D'.repeat(300) });
    expect(layoutCalls('desktop:updateProcess').at(-1)).toMatchObject({
      command: 'http://localhost:5173/docs', name: 'D'.repeat(255) + '…'
    });
  });

  it('docks and comes back as a pane; moves to another desktop and answers from there', async () => {
    seed([shell]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');

    browserPanelStore.present(panel.id, 'dock');
    expect(dockStore.isDocked('d1', panel.id)).toBe(true);
    expect(desktopStore.visiblePaneLayout('d1')).toBeNull();
    expect(layoutCalls('desktop:setPlacement').at(-1)).toMatchObject({ processId: panel.id, placement: 'drawer' });

    browserPanelStore.present(panel.id, 'tile');
    expect(dockStore.isDocked('d1', panel.id)).toBe(false);
    expect(desktopStore.visiblePaneLayout('d1')).not.toBeNull();

    expect(desktopStore.moveProcess(panel.id, 'd2')).toBe(true);
    expect(d1().processes.some((p) => p.id === panel.id)).toBe(false);
    expect(browserPanelStore.panelsFor('d2').map((p) => p.id)).toEqual([panel.id]);
    const { panels } = (await browserPanelStore.execute({ cmd: 'list' })) as { panels: { id: string; desktopId: string }[] };
    expect(panels).toEqual([expect.objectContaining({ id: panel.id, desktopId: 'd2' })]);
  });

  it('closing it removes its row and its page, and asks no session manager for anything', async () => {
    seed([shell]);
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');
    browserPanelStore.close(panel.id);
    expect(d1().processes.some((p) => p.id === panel.id)).toBe(false);
    expect(browserPanelStore.get(panel.id)).toBeUndefined();
    expect(layoutCalls('desktop:removeProcess')).toContainEqual(expect.objectContaining({ processId: panel.id }));
    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it('closing the focused panel of a layout hands the front to its neighbour pane: the layout stays on screen', async () => {
    // A shell that is not one of the panes, and two terminals side by side with the page beside them.
    // The fallback front (a PowerShell process first) is the shell outside the layout: handing it
    // the front hid the whole layout and showed that shell alone.
    seed([
      shell,
      { id: 'a', name: 'A', type: 'pty', command: 'htop', args: [], isForeground: false },
      { id: 'b', name: 'B', type: 'pty', command: 'htop', args: [], isForeground: false }
    ]);
    desktopStore.foregroundProcess('d1', 'a');
    desktopStore.tileProcess('d1', 'b');
    const panel = await browserPanelStore.open('d1', 'http://localhost:5173/');
    expect(desktopStore.visiblePaneLayout('d1')).not.toBeNull();
    const before = leaves(desktopStore.visiblePaneLayout('d1')!.root);
    expect(before).toContain(panel.id);
    expect(before).not.toContain('ps');

    desktopStore.focusSplitPane('d1', panel.id);
    expect(d1().foregroundProcessId).toBe(panel.id);
    browserPanelStore.close(panel.id);

    const after = desktopStore.visiblePaneLayout('d1');
    expect(after).not.toBeNull();
    expect(leaves(after!.root)).toEqual(before.filter((id) => id !== panel.id));
    expect(d1().foregroundProcessId).toBe(before[before.indexOf(panel.id) - 1]);
  });

  it('restore brings a panel back from its row: its page loads, nothing connects, and it is not the anchor', async () => {
    seed([shell, { id: 'browser-1', name: 'Docs', type: 'browser', command: 'http://localhost:5173/docs', isForeground: false }]);
    await settle();
    const row = d1().processes.find((p) => p.id === 'browser-1')!;
    expect(row).toMatchObject({ type: 'browser', command: 'http://localhost:5173/docs', state: 'running' });
    expect(browserPanelStore.get('browser-1')?.url).toBe('http://localhost:5173/docs');
    expect(d1().foregroundProcessId).toBe('ps');
    expect(layoutCalls('desktop:addProcess')).toEqual([]);
  });

  it('a panel that was in front takes the front back once its page is up', async () => {
    seed([{ ...shell, isForeground: false },
      { id: 'browser-1', name: 'Docs', type: 'browser', command: 'http://localhost:5173/', isForeground: true }]);
    await settle();
    expect(d2()).toBeDefined();
    expect(d1().foregroundProcessId).toBe('browser-1');
  });

  it('an old browser attachment row becomes a docked process once, and the row is forgotten', async () => {
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{
        id: 'd1', name: 'One', sortOrder: 0, isActive: true, processes: [shell],
        attachments: [{ id: 'browser-old', kind: 'browser', payload: { url: 'http://localhost:3000/' } }]
      }]
    }));
    await settle();
    expect(d1().processes.find((p) => p.id === 'browser-old')).toMatchObject({ type: 'browser', command: 'http://localhost:3000/' });
    expect(dockStore.isDocked('d1', 'browser-old')).toBe(true);
    expect(d1().foregroundProcessId).toBe('ps');
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'browser-old' });
  });
});
