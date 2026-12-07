import { describe, it, expect, vi, beforeEach } from 'vitest';

const h = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  request: vi.fn()
}));

vi.mock('./messages', () => ({
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!h.handlers.has(type)) h.handlers.set(type, new Set());
    h.handlers.get(type)!.add(handler);
    return () => { h.handlers.get(type)?.delete(handler); };
  }),
  onConnectionChange: vi.fn(() => () => {}),
  send: vi.fn(),
  discardQueued: vi.fn()
}));
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => h.request(...a) }));

import { localHolder, parseLocalHolder, describeLocalHolder } from './local-holder.svelte';

const emit = (type: string, payload: unknown) => h.handlers.get(type)?.forEach((fn) => fn(payload));

/** The incident: an elevated daemon in session 0, a non-elevated window in session 1. */
const incident = { held: true, pid: 4242, sessionId: 0, elevated: 'unknown', ownSessionId: 1, ownElevated: false };

beforeEach(() => {
  localHolder.reset();
  h.handlers.clear();
  h.request.mockReset();
  h.request.mockResolvedValue({ ok: true, value: { held: false } });
  localHolder.initialize();
});

describe('parseLocalHolder', () => {
  it('reads a held socket', () => {
    expect(parseLocalHolder(incident)).toEqual({ pid: 4242, sessionId: 0, elevated: 'unknown', ownSessionId: 1, ownElevated: false });
  });
  it('is null when nothing is held, or the payload is not one', () => {
    expect(parseLocalHolder({ held: false })).toBeNull();
    expect(parseLocalHolder(null)).toBeNull();
    expect(parseLocalHolder('x')).toBeNull();
  });
});

describe('describeLocalHolder', () => {
  it('names the pid, session 0 and why', () => {
    const text = describeLocalHolder(parseLocalHolder(incident)!);
    expect(text).toContain('pid 4242');
    expect(text).toContain('session 0');
    expect(text).toContain('as administrator or as another user');
  });
  it('says elevated plainly when the token was read', () => {
    expect(describeLocalHolder(parseLocalHolder({ ...incident, elevated: 'yes', sessionId: 1 })!)).toContain('runs as administrator, so this window will not use it');
  });
  it('says when no process can be named', () => {
    expect(describeLocalHolder(parseLocalHolder({ ...incident, pid: null, sessionId: null })!)).toContain('cannot identify');
  });
});

describe('the banner follows the backend', () => {
  it('asks on load, for a holder raised before the page subscribed', async () => {
    localHolder.reset();
    h.request.mockResolvedValue({ ok: true, value: incident });
    localHolder.initialize();
    await vi.waitFor(() => expect(localHolder.holder?.pid).toBe(4242));
    expect(h.request).toHaveBeenCalledWith('connection:getLocalHolder', {});
  });

  it('appears on connection:localHolder and goes on held: false', () => {
    emit('connection:localHolder', incident);
    expect(localHolder.holder?.pid).toBe(4242);
    emit('connection:localHolder', { held: false });
    expect(localHolder.holder).toBeNull();
  });
});

describe('Stop it and start fresh', () => {
  it('sends the holder pid, and reloads once the window has its own server', async () => {
    emit('connection:localHolder', incident);
    h.request.mockResolvedValue({ ok: true, value: { stopped: true, connected: true, message: 'ok' } });
    const reload = vi.fn();
    expect(await localHolder.stopAndStartFresh(reload)).toBe(true);
    expect(h.request).toHaveBeenLastCalledWith('connection:stopLocalHolder', { pid: 4242 });
    expect(reload).toHaveBeenCalledOnce();
    expect(localHolder.holder).toBeNull();
  });

  it('keeps the banner and shows the reason when it did not stop', async () => {
    emit('connection:localHolder', incident);
    h.request.mockResolvedValue({ ok: true, value: { stopped: false, connected: false, message: 'It did not stop, and it runs elevated' } });
    const reload = vi.fn();
    expect(await localHolder.stopAndStartFresh(reload)).toBe(false);
    expect(reload).not.toHaveBeenCalled();
    expect(localHolder.holder?.pid).toBe(4242);
    expect(localHolder.error).toContain('runs elevated');
  });
});
