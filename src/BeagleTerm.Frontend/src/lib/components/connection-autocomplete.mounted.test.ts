// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL picker; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend, linkListeners } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  linkListeners: new Set<(change: { status: string }) => void>()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: (listener: (change: { status: string }) => void) => {
    linkListeners.add(listener);
    return () => linkListeners.delete(listener);
  },
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import ConnectionAutocomplete from './ConnectionAutocomplete.svelte';
import { DEFAULT_RPC_TIMEOUT_MS } from '$lib/stores/rpc';

/**
 * The picker's connection list used to be a bare `connections:list` send plus a listener on the
 * `:result` broadcast: no deadline, no correlation, no settle on a dropped link. Under E2E load
 * the reply was lost and the rail stayed empty ("rail survives a reload"). It is a correlated
 * request now; these pin the outcomes the bare version could not produce.
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConnectionAutocomplete as never, {
    target: host,
    props: { mode: 'empty-desktop', onSelectConnection: vi.fn(), onRunCommand: vi.fn(), onClose: vi.fn() }
  }) as Record<string, unknown>;
  return host;
}

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sentOf(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

function listenerCount(type: string): number {
  return handlers.get(type)?.size ?? 0;
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

const names = (root: HTMLElement) =>
  [...root.querySelectorAll('.item-name')].map((n) => n.textContent);

beforeEach(() => vi.useFakeTimers());

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  handlers.clear();
  // linkListeners is NOT cleared: rpc.ts registers its disconnect sweep once, at import.
  mockSend.mockReset();
  vi.useRealTimers();
});

describe('ConnectionAutocomplete connection list', () => {
  it('sends one correlated request and renders its answer, deduplicated by URI', async () => {
    const root = render();
    await settle();
    const [req] = sentOf('connections:list');
    expect(sentOf('connections:list')).toHaveLength(1);
    expect(typeof req.correlationId).toBe('string');

    deliver('connections:list:result', {
      correlationId: req.correlationId,
      connections: [
        { kind: 'local', name: 'Local PowerShell' },
        { kind: 'workspace', name: 'prod', uri: 'workspace://u@prod' },
        { kind: 'workspace', name: 'prod-alias', uri: 'workspace://u@prod' }
      ]
    });
    await settle();
    expect(names(root)).toEqual(['Local PowerShell', 'prod']);
    expect(listenerCount('connections:list:result')).toBe(0);
  });

  it("ignores another request's answer, and an id-less broadcast", async () => {
    const root = render();
    await settle();
    deliver('connections:list:result', { correlationId: 'someone-else', connections: [{ kind: 'local', name: 'X' }] });
    deliver('connections:list:result', { connections: [{ kind: 'local', name: 'Y' }] });
    await settle();
    expect(names(root)).toEqual([]);
    expect(listenerCount('connections:list:result')).toBe(1);
  });

  it('ends in an error with a Retry when the backend goes silent, not an empty list forever', async () => {
    const root = render();
    await settle();
    await vi.advanceTimersByTimeAsync(DEFAULT_RPC_TIMEOUT_MS + 1);
    await settle();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Could not load connections');
    expect(listenerCount('connections:list:result')).toBe(0);

    (root.querySelector('.autocomplete-retry') as HTMLButtonElement).click();
    await settle();
    const sent = sentOf('connections:list');
    expect(sent).toHaveLength(2);
    expect(root.querySelector('[role="alert"]')).toBeNull();
    deliver('connections:list:result', { correlationId: sent[1].correlationId, connections: [{ kind: 'local', name: 'L' }] });
    await settle();
    expect(names(root)).toEqual(['L']);
  });

  it('shows an error when the transport drops mid-request', async () => {
    const root = render();
    await settle();
    for (const l of [...linkListeners]) l({ status: 'disconnected' });
    await settle();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Could not load connections');
  });

  it('stops waiting when destroyed with the request in flight, and tells the backend', async () => {
    render();
    await settle();
    const [req] = sentOf('connections:list');
    await unmount(mounted!);
    mounted = null;
    expect(listenerCount('connections:list:result')).toBe(0);
    expect(sentOf('rpc:cancel')).toEqual([{ correlationId: req.correlationId }]);
  });
});
