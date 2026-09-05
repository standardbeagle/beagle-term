import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { dockStore, DOCK_DEFAULT_WIDTH, DOCK_MIN_WIDTH, DOCK_MAX_WIDTH } from './dock.svelte';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** Reply to all three pref gets, which is what flips the store into "loaded". */
function completeLoad(docked: Record<string, string[]> | null = null) {
  emit('ui:pref:value', { key: 'dock.docked', value: docked ? JSON.stringify(docked) : null });
  emit('ui:pref:value', { key: 'dock.width', value: null });
  emit('ui:pref:value', { key: 'dock.collapsed', value: null });
}

function setCalls(key: string) {
  return mockSend.mock.calls.filter(
    (c) => c[0] === 'ui:pref:set' && (c[1] as { key: string }).key === key
  );
}

beforeEach(() => {
  dockStore.cleanup();
  handlers.clear();
  mockSend.mockClear();
});

describe('dockStore', () => {
  it('docks and undocks a process, scoped to its desktop', () => {
    dockStore.initialize();
    completeLoad();

    dockStore.dock('d1', 'p1');
    dockStore.dock('d2', 'p2');

    expect(dockStore.dockedFor('d1')).toEqual(['p1']);
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
    expect(dockStore.isDocked('d1', 'p2')).toBe(false);

    dockStore.undock('d1', 'p1');
    expect(dockStore.dockedFor('d1')).toEqual([]);
    // The other desktop is untouched.
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
  });

  it('keeps dock order and ignores a duplicate dock', () => {
    dockStore.initialize();
    completeLoad();

    dockStore.dock('d1', 'a');
    dockStore.dock('d1', 'b');
    dockStore.dock('d1', 'a');

    expect(dockStore.dockedFor('d1')).toEqual(['a', 'b']);
  });

  it('does not persist before the stored values have arrived', () => {
    dockStore.initialize();

    // A dock BEFORE the load completes must not write — that would race the in-flight
    // reads and overwrite the stored rail with a half-built one.
    dockStore.dock('d1', 'p1');
    expect(setCalls('dock.docked')).toHaveLength(0);

    completeLoad();
    dockStore.dock('d1', 'p2');
    expect(setCalls('dock.docked').length).toBeGreaterThan(0);
  });

  it('restores a persisted rail', () => {
    dockStore.initialize();
    completeLoad({ d1: ['p1', 'p2'] });

    expect(dockStore.dockedFor('d1')).toEqual(['p1', 'p2']);
  });

  it('treats a corrupt stored value as an empty rail rather than throwing', () => {
    dockStore.initialize();
    expect(() => {
      emit('ui:pref:value', { key: 'dock.docked', value: '{not json' });
      emit('ui:pref:value', { key: 'dock.width', value: null });
      emit('ui:pref:value', { key: 'dock.collapsed', value: null });
    }).not.toThrow();

    expect(dockStore.dockedFor('d1')).toEqual([]);
  });

  it('reconcile drops ids whose process is gone but keeps the rest', () => {
    dockStore.initialize();
    completeLoad({ d1: ['gone', 'alive'] });

    dockStore.reconcile('d1', ['alive']);

    expect(dockStore.dockedFor('d1')).toEqual(['alive']);
  });

  it('reconcile keeps an exited-but-still-present process docked', () => {
    dockStore.initialize();
    completeLoad({ d1: ['exited-but-listed'] });

    // Exited processes remain in the desktop's process list; the rail is where the user
    // notices the outcome, so reconcile must not treat "exited" as "gone".
    dockStore.reconcile('d1', ['exited-but-listed']);

    expect(dockStore.dockedFor('d1')).toEqual(['exited-but-listed']);
  });

  it('reconcile does not write when nothing changed', () => {
    dockStore.initialize();
    completeLoad({ d1: ['a'] });
    mockSend.mockClear();

    dockStore.reconcile('d1', ['a']);

    expect(setCalls('dock.docked')).toHaveLength(0);
  });

  it('clamps width and resets to the default', () => {
    dockStore.initialize();
    completeLoad();

    dockStore.setWidth(10_000);
    expect(dockStore.width).toBe(DOCK_MAX_WIDTH);

    dockStore.setWidth(1);
    expect(dockStore.width).toBe(DOCK_MIN_WIDTH);

    dockStore.resetWidth();
    expect(dockStore.width).toBe(DOCK_DEFAULT_WIDTH);
  });

  it('forgetDesktop clears only that desktop', () => {
    dockStore.initialize();
    completeLoad({ d1: ['p1'], d2: ['p2'] });

    dockStore.forgetDesktop('d1');

    expect(dockStore.dockedFor('d1')).toEqual([]);
    expect(dockStore.dockedFor('d2')).toEqual(['p2']);
  });

  it('toggle flips both ways', () => {
    dockStore.initialize();
    completeLoad();

    dockStore.toggle('d1', 'p1');
    expect(dockStore.isDocked('d1', 'p1')).toBe(true);

    dockStore.toggle('d1', 'p1');
    expect(dockStore.isDocked('d1', 'p1')).toBe(false);
  });
});
