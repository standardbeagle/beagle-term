// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL viewer components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick, flushSync } from 'svelte';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected',
  discardQueued: () => {}
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { activeSessionId: 'ACTIVE-TAB-SESSION' } }));

import ViewerPanelBody from './ViewerPanelBody.svelte';
import type { ViewerHostLookup } from '$lib/utils/viewer-owner';

/**
 * A viewer panel restored after a live upgrade (daemon handed over, GUI restarted) read through a
 * session-manager id minted before it, and showed "Session '…' is not registered." as its whole
 * content, for good. Its binding is its owner's process id and the file's host; the session is
 * resolved from what is live now, and a new one remounts the viewer.
 */

// The page's session managers, as the lookup sees them: reactive, so a reconnect re-resolves.
const live = $state<{ managers: Record<string, string> }>({ managers: {} });
const lookup: ViewerHostLookup = {
  isLive: (id) => live.managers[id] === 'connected',
  hostKeyOf: (src) => (src && src.kind !== 'local' && src.uri ? 'wsl:Ubuntu' : undefined),
  liveOn: (key) => (key === 'wsl:Ubuntu'
    ? Object.keys(live.managers).find((id) => id.startsWith('wsl-') && live.managers[id] === 'connected')
    : undefined),
  hostLabel: () => 'Ubuntu'
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  host?.remove();
  handlers.clear();
  mockSend.mockReset();
  live.managers = {};
});

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function viewOpens(): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === 'view:open').map((c) => c[1]);
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

// As restore brings the rows back: the viewer names its owner by process id and records the host;
// the owner still carries the session-manager id it had before the handover.
const viewer = { id: 'viewer-1', command: '/home/u/.beagle-term/agent-plugin/SKILL.md', viewerOwnerProcessId: 'ps', viewerHost: { kind: 'wsl' as const, uri: 'wsl://Ubuntu' } };

function mountPanel(processes: { id: string; type: 'powershell'; name: string; sessionManagerId?: string }[]) {
  const props = $state({ process: viewer, processes, lookup, onClose: vi.fn() });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ViewerPanelBody, { target: host, props }) as Record<string, unknown>;
  return { el: host, props };
}

describe('a restored viewer panel rebinds to its owner\'s live session', () => {
  it('waits for the host while the recorded session is dead, then reads through the owner\'s new session', async () => {
    const { el, props } = mountPanel([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'sm-before-handover' }]);
    await settle();

    // The dead id is never asked with: a quiet waiting state, not an error.
    expect(viewOpens()).toEqual([]);
    expect(el.querySelector('[data-testid="viewer-waiting"]')?.textContent).toContain('Waiting for Ubuntu');
    expect(el.textContent).not.toContain('not registered');

    // The owner reconnects (restore's connect) under a new session-manager id.
    live.managers = { 'wsl-sm-2': 'connected' };
    props.processes = [{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-2' }];
    flushSync();
    await settle();

    expect(el.querySelector('[data-testid="viewer-waiting"]')).toBeNull();
    expect(viewOpens()).toHaveLength(1);
    expect(viewOpens()[0]).toMatchObject({ path: viewer.command, sessionId: 'wsl-sm-2' });
  });

  it('asks again when the host drops and comes back: the viewer remounts on the live session', async () => {
    live.managers = { 'wsl-sm-2': 'connected' };
    const { el, props } = mountPanel([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-2' }]);
    await settle();
    expect(viewOpens()).toHaveLength(1);

    live.managers = { 'wsl-sm-2': 'reconnecting' };
    flushSync();
    await settle();
    expect(el.querySelector('[data-testid="viewer-waiting"]')).not.toBeNull();

    live.managers = { 'wsl-sm-3': 'connected' };
    props.processes = [{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-3' }];
    flushSync();
    await settle();
    expect(viewOpens()).toHaveLength(2);
    expect(viewOpens()[1].sessionId).toBe('wsl-sm-3');
  });

  it('an owner that is gone reads through any live session on the file\'s host, never this machine', async () => {
    live.managers = { 'local-sm': 'connected', 'wsl-sm-9': 'connected' };
    mountPanel([]);
    await settle();
    expect(viewOpens()).toHaveLength(1);
    expect(viewOpens()[0].sessionId).toBe('wsl-sm-9');
  });

  it('a backend that cannot reach the session says so, and the panel shows waiting, not the raw error', async () => {
    live.managers = { 'wsl-sm-2': 'connected' };
    const { el } = mountPanel([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-2' }]);
    await settle();
    const { correlationId } = viewOpens()[0];
    deliver('view:info', { path: viewer.command, exists: false, sessionUnavailable: true, correlationId });
    await settle();

    expect(el.querySelector('[data-testid="viewer-host-unavailable"]')).not.toBeNull();
    expect(el.querySelector('.error-state')).toBeNull();
    // No folder probe through a session the backend just said it cannot reach.
    expect(mockSend.mock.calls.some((c) => c[0] === 'filetree:stat')).toBe(false);
  });
});

/**
 * The modal overlay is drawn through the same body, so it rebinds by the same rule while it is open:
 * it used to resolve its session once and keep reading through an id a reconnect had retired.
 */
describe('the viewer overlay rebinds while it is open', () => {
  function mountOverlay(processes: { id: string; type: 'powershell'; name: string; sessionManagerId?: string }[]) {
    const onClose = vi.fn();
    const props = $state({ process: { ...viewer, id: 'viewer:d1' }, processes, lookup, onClose, overlay: true, cache: null, binding: 3, onPanel: vi.fn() });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(ViewerPanelBody, { target: host, props }) as Record<string, unknown>;
    return { el: host, props, onClose };
  }

  it('is drawn as the overlay (not a panel), and asks again through the owner\'s new session after a reconnect', async () => {
    live.managers = { 'wsl-sm-2': 'connected' };
    const { el, props } = mountOverlay([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-2' }]);
    await settle();
    expect(el.querySelector('[data-testid="viewer-panel"]')).toBeNull();
    expect(viewOpens()).toHaveLength(1);
    expect(viewOpens()[0].sessionId).toBe('wsl-sm-2');

    live.managers = { 'wsl-sm-2': 'reconnecting' };
    flushSync();
    await settle();
    expect(el.querySelector('[data-testid="viewer-waiting"]')?.textContent).toContain('Waiting for Ubuntu');

    live.managers = { 'wsl-sm-3': 'connected' };
    props.processes = [{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'wsl-sm-3' }];
    flushSync();
    await settle();
    expect(el.querySelector('[data-testid="viewer-waiting"]')).toBeNull();
    expect(viewOpens()).toHaveLength(2);
    expect(viewOpens()[1]).toMatchObject({ path: viewer.command, sessionId: 'wsl-sm-3' });
  });

  it('while it waits it still offers Close, since it covers the terminal', async () => {
    const { el, onClose } = mountOverlay([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'dead' }]);
    await settle();
    const close = el.querySelector('[data-testid="viewer-waiting"] button') as HTMLButtonElement;
    expect(close?.textContent).toBe('Close');
    close.click();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('a panel waiting offers no Close of its own (its pane controls close it)', async () => {
    const { el } = mountPanel([{ id: 'ps', type: 'powershell', name: 'PowerShell', sessionManagerId: 'dead' }]);
    await settle();
    expect(el.querySelector('[data-testid="viewer-waiting"] button')).toBeNull();
  });
});
