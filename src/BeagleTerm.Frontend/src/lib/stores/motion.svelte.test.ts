// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach } from 'vitest';

// The motion tier relays the host's decision: it tells the host the page's two facts and writes the answer to the root.
const handlers = new Map<string, Set<(p: unknown) => void>>();
const sent: Array<{ type: string; payload: unknown }> = [];
const connection = new Set<(c: { status: string; reconnected: boolean }) => void>();
vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(h);
    return () => handlers.get(type)?.delete(h);
  },
  send: (type: string, payload: unknown) => sent.push({ type, payload }),
  onConnectionChange: (h: (c: { status: string; reconnected: boolean }) => void) => { connection.add(h); return () => connection.delete(h); },
  discardQueued: vi.fn()
}));

let reduced = false;
const mediaListeners = new Set<() => void>();
window.matchMedia = ((query: string) => ({
  get matches() { return query.includes('reduce') && reduced; },
  media: query,
  addEventListener: (_: string, l: () => void) => mediaListeners.add(l),
  removeEventListener: (_: string, l: () => void) => mediaListeners.delete(l)
})) as unknown as typeof window.matchMedia;

const { createMotionStore } = await import('./motion.svelte');

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
const inputs = () => sent.filter((m) => m.type === 'motion:input').map((m) => m.payload);

describe('motion store', () => {
  let motion: ReturnType<typeof createMotionStore>;
  beforeEach(() => {
    handlers.clear();
    sent.length = 0;
    connection.clear();
    mediaListeners.clear();
    reduced = false;
    delete document.documentElement.dataset.motion;
    motion = createMotionStore(document);
  });

  it('tells the host its facts on start, and sets nothing until the host answers', () => {
    motion.start();
    expect(inputs()).toEqual([{ preference: 'auto', reducedMotion: false }]);
    expect(motion.tier).toBeNull();
    expect(document.documentElement.dataset.motion).toBeUndefined();
  });

  it("writes the host's tier to the root, and keeps its reasons", () => {
    motion.start();
    emit('motion:tier', { tier: 'calm', reasons: ['on battery'] });
    expect(document.documentElement.dataset.motion).toBe('calm');
    expect(motion.tier).toBe('calm');
    expect(motion.reasons).toEqual(['on battery']);
    expect(motion.isStatic).toBe(false);
    emit('motion:tier', { tier: 'static', reasons: ['power saver'] });
    expect(document.documentElement.dataset.motion).toBe('static');
    expect(motion.isStatic).toBe(true);
  });

  it('ignores a tier it does not know', () => {
    motion.start();
    emit('motion:tier', { tier: 'wild' });
    expect(motion.tier).toBeNull();
    expect(document.documentElement.dataset.motion).toBeUndefined();
  });

  it("passes the user's setting and reduced motion on as facts, never deciding from them", () => {
    motion.start();
    motion.setPreference('never');
    expect(inputs().at(-1)).toEqual({ preference: 'never', reducedMotion: false });
    expect(motion.tier).toBeNull();
    reduced = true;
    for (const l of mediaListeners) l();
    expect(inputs().at(-1)).toEqual({ preference: 'never', reducedMotion: true });
  });

  it('says it again to a backend that came back', () => {
    motion.start();
    const before = inputs().length;
    for (const h of connection) h({ status: 'connected', reconnected: true });
    expect(inputs().length).toBe(before + 1);
  });
});
