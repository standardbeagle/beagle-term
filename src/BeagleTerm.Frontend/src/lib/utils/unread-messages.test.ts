import { describe, it, expect } from 'vitest';
import { mergeShown, readMessages, unreadOf, unreadWords } from './unread-messages';

describe('unread messages on the wire', () => {
  it('reads the count, and tells "none" from "not said"', () => {
    expect(unreadOf({ unread: 2 })).toBe(2);
    expect(unreadOf({ unread: 0 })).toBe(0);
    for (const v of [undefined, null, {}, { unread: '2' }, { unread: -1 }, { unread: NaN }]) expect(unreadOf(v)).toBeNull();
  });

  it('names the sender, its host, and BeagleTerm’s own alerts', () => {
    const [a, b, c, d] = readMessages([
      { messageId: 'm1', text: 'x', from: { address: '%1', paneId: '%1', name: 'lead' }, sentAt: '2026-12-01T00:00:00Z' },
      { messageId: 'm2', text: 'x', from: { address: 'beagleterm', name: 'BeagleTerm fleet' } },
      { messageId: 'm3', text: 'x', from: { address: 'buildhost/%2', paneId: '%2', host: 'buildhost' } },
      { messageId: 'm4', text: 'x', from: { address: 'client:9' } },
      { messageId: 5, text: 'x' }, null
    ]);
    expect(a).toMatchObject({ from: 'lead', alert: false, sentAt: Date.parse('2026-12-01T00:00:00Z') });
    expect(b).toMatchObject({ from: 'BeagleTerm fleet', alert: true, sentAt: null });
    expect(c.from).toBe('%2 on buildhost');
    expect(d.from).toBe('a command outside any terminal');
  });

  it('says how many in words', () => {
    expect(unreadWords(1)).toBe('1 unread message');
    expect(unreadWords(2)).toBe('2 unread messages');
  });

  it('keeps a message on screen when the agent reads it meanwhile, marked read', () => {
    const [m1, m2] = readMessages([{ messageId: 'm1', text: 'a' }, { messageId: 'm2', text: 'b' }]);
    const first = mergeShown([], [m1]);
    const then = mergeShown(first, [m2]);
    expect(then.map((m) => [m.messageId, m.readSince])).toEqual([['m1', true], ['m2', false]]);
  });
});
