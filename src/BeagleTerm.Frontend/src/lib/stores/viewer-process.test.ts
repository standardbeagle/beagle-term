/**
 * A file or folder viewer shown beside the terminal is a `viewer` desktop process: placed as a pane
 * beside what is in front (which keeps the keyboard), persisted as a row whose command is its path and
 * whose session key is the terminal whose host the file is on, restored from that row, and closed
 * without asking any session manager for anything.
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
import { browserPanelStore } from './browser-panels.svelte';
import { viewerPanels } from './viewer-panels';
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

describe('a viewer panel is a desktop process', () => {
  it('opens as a pane beside the terminal, which keeps the keyboard, persisted with its path and owner', () => {
    seed([shell]);
    const id = viewerPanels.open('d1', '/srv/clips/take1.mp4', { owner: 'ps', beside: 'ps' })!;

    expect(d1().processes.find((p) => p.id === id)).toMatchObject({
      type: 'viewer', command: '/srv/clips/take1.mp4', name: 'take1.mp4', viewerOwnerProcessId: 'ps'
    });
    expect(d1().foregroundProcessId).toBe('ps');
    expect(leaves(desktopStore.visiblePaneLayout('d1')!.root)).toEqual(['ps', id]);
    expect(layoutCalls('desktop:addProcess')).toContainEqual(expect.objectContaining({
      desktopId: 'd1', process: expect.objectContaining({ id, type: 'viewer', command: '/srv/clips/take1.mp4', sessionKey: 'ps' })
    }));
  });

  it('pointing it at another file writes the row; closing it asks no session manager for anything', () => {
    seed([shell]);
    const id = viewerPanels.open('d1', '/srv/clips', { owner: 'ps', beside: 'ps' })!;
    viewerPanels.pin(id, '/srv/clips/2026');
    expect(layoutCalls('desktop:updateProcess').at(-1)).toMatchObject({ processId: id, command: '/srv/clips/2026', name: '2026' });

    desktopStore.killProcess('d1', id);
    expect(d1().processes.some((p) => p.id === id)).toBe(false);
    expect(layoutCalls('desktop:removeProcess')).toContainEqual(expect.objectContaining({ processId: id }));
    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it('restore brings it back from its row, bound to the same owner, without connecting anything', async () => {
    seed([shell, { id: 'viewer-1', name: 'take1.mp4', type: 'viewer', command: '/srv/clips/take1.mp4', sessionKey: 'ps', isForeground: false }]);
    await settle();
    expect(d1().processes.find((p) => p.id === 'viewer-1')).toMatchObject({
      type: 'viewer', command: '/srv/clips/take1.mp4', viewerOwnerProcessId: 'ps', state: 'running'
    });
    expect(d1().foregroundProcessId).toBe('ps');
    expect(layoutCalls('desktop:addProcess')).toEqual([]);
  });

  it('records the host the file is on, from its owner, so it never falls back to this machine', () => {
    seed([{ ...shell, sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' }]);
    const id = viewerPanels.open('d1', '/home/u/notes', { owner: 'ps', beside: 'ps' })!;
    const row = d1().processes.find((p) => p.id === id)!;
    expect(row.viewerHost).toEqual({ kind: 'wsl', uri: 'wsl://Ubuntu' });
    // Not a session of its own on that host: nothing connects a viewer.
    expect(row.source).toBeUndefined();
    expect(layoutCalls('desktop:addProcess')).toContainEqual(expect.objectContaining({
      process: expect.objectContaining({ id, sessionKey: 'ps', sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' })
    }));
  });

  it('restore keeps the binding durable: owner process id and host, never a session-manager id', async () => {
    seed([shell, {
      id: 'viewer-1', name: 'SKILL.md', type: 'viewer', command: '/home/u/SKILL.md', sessionKey: 'ps',
      sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu', isForeground: false
    }]);
    await settle();
    const row = d1().processes.find((p) => p.id === 'viewer-1')!;
    expect(row).toMatchObject({ viewerOwnerProcessId: 'ps', viewerHost: { kind: 'wsl', uri: 'wsl://Ubuntu' } });
    expect(row.sessionManagerId).toBeUndefined();
    expect(row.source).toBeUndefined();
  });
});
