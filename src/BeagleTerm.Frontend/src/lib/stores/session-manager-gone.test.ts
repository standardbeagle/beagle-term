import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>()
}));

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn()
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

import { onSessionManagerGone } from './session-manager-gone';
import { capabilityRegistry } from './capabilities.svelte';

describe('onSessionManagerGone', () => {
  beforeEach(() => handlers.clear());

  it('reports a closed manager and nothing else', () => {
    const gone: string[] = [];
    const off = onSessionManagerGone((id) => gone.push(id));

    emit('sm:disconnected', { sessionManagerId: 'sm-1' });
    // Retained: the daemon kept it for work the disconnect did not name — still live.
    emit('sm:disconnected', { sessionManagerId: 'sm-2', retained: true });
    // No id, or an empty one, names nothing: never a wildcard.
    emit('sm:disconnected', {});
    emit('sm:disconnected', { sessionManagerId: '' });
    emit('sm:disconnected', null);

    expect(gone).toEqual(['sm-1']);
    off();
    emit('sm:disconnected', { sessionManagerId: 'sm-3' });
    expect(gone).toEqual(['sm-1']);
  });

  // A store wired through the shared rule: retained keeps, closed forgets.
  it('a retained manager keeps its capabilities; a closed one loses them', () => {
    capabilityRegistry.initialize();
    emit('capabilities:listed', {
      sessionManagerId: 'sm-a',
      capabilities: [{ id: 'fs.watch', available: true }]
    });
    emit('capabilities:listed', {
      sessionManagerId: 'sm-b',
      capabilities: [{ id: 'fs.watch', available: true }]
    });
    expect(capabilityRegistry.isAvailable('sm-a', 'fs.watch')).toBe(true);
    expect(capabilityRegistry.isAvailable('sm-b', 'fs.watch')).toBe(true);

    emit('sm:disconnected', { sessionManagerId: 'sm-a', retained: true });
    emit('sm:disconnected', { sessionManagerId: 'sm-b' });

    expect(capabilityRegistry.isAvailable('sm-a', 'fs.watch')).toBe(true);
    expect(capabilityRegistry.isAvailable('sm-b', 'fs.watch')).toBe(false);
  });
});
