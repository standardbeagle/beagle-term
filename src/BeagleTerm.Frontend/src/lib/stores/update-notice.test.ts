import { beforeEach, describe, expect, it, vi } from 'vitest';

const h = vi.hoisted(() => ({
  handlers: new Map<string, (p: unknown) => void>(),
  link: null as ((c: { status: string }) => void) | null,
  send: vi.fn((..._a: unknown[]): string => 'sent')
}));
vi.mock('./messages', () => ({
  on: (t: string, fn: (p: unknown) => void) => { h.handlers.set(t, fn); return () => h.handlers.delete(t); },
  send: (...a: unknown[]) => h.send(...a),
  onConnectionChange: (fn: (c: { status: string }) => void) => { h.link = fn; return () => {}; }
}));

import { updateNoticeStore as store } from './update-notice.svelte';

const GOES = '2027-01-01T12:01:00.0000000Z';
const LIMIT = '2027-01-01T13:00:00.0000000Z';
const push = (p: Record<string, unknown> = {}) => h.handlers.get('update:notice')!({ id: 'n1', goesAt: GOES, limitAt: LIMIT, choice: null, ...p });

beforeEach(() => { push({ id: null }); h.send.mockReset(); h.send.mockReturnValue('sent'); });

describe('updateNoticeStore', () => {
  it('asks when the link is up, so a reloaded page learns what it missed', () => {
    h.link!({ status: 'disconnected' });
    expect(h.send).not.toHaveBeenCalled();
    h.link!({ status: 'connected' });
    expect(h.send).toHaveBeenCalledWith('update:notice:get', {});
  });

  it('holds the notice until it is withdrawn', () => {
    push();
    expect(store.notice).toEqual({ id: 'n1', goesAt: Date.parse(GOES), limitAt: Date.parse(LIMIT), choice: null });
    push({ id: null, goesAt: null, limitAt: null });
    expect(store.notice).toBeNull();
  });

  it('shows nothing for a notice without its times', () => {
    push({ goesAt: 'soon' });
    expect(store.notice).toBeNull();
  });

  it('sends a choice with the id of its notice, and holds it as sent until the next word', () => {
    push();
    store.choose('delay');
    expect(h.send).toHaveBeenCalledWith('update:notice:answer', { id: 'n1', choice: 'delay' });
    expect(store.sent).toBe('delay');
    push({ choice: 'delay' });
    expect(store.sent).toBeNull();
    expect(store.notice?.choice).toBe('delay');
  });

  it('does not take a refused choice for a sent one', () => {
    push();
    h.send.mockReturnValue('refused');
    store.choose('wait');
    expect(store.sent).toBeNull();
  });

  it('says that a choice was not saved until the next one', () => {
    push();
    store.choose('delay');
    push({ notSaved: true });
    expect([store.sent, store.notSaved]).toEqual([null, true]);
    store.choose('delay');
    expect(store.notSaved).toBe(false);
  });

  it('sends nothing without a notice', () => {
    store.choose('now');
    expect(h.send).not.toHaveBeenCalled();
  });
});
