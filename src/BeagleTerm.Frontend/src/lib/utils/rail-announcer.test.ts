import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createAnnouncer, ANNOUNCE_INTERVAL_MS } from './rail-announcer';

/** The announcer on vitest's fake clock: every emission and the moment it happened. */
function harness() {
  const said: { at: number; text: string }[] = [];
  const a = createAnnouncer((text) => said.push({ at: Date.now(), text }));
  return { a, said };
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(1_000_000);
});

afterEach(() => {
  vi.useRealTimers();
});

describe('the rail announcer (spec §5.3): at most one message per 2s, merged, never dropped', () => {
  it('says the first message at once', () => {
    const { a, said } = harness();
    a.say('Closed "api"');
    expect(said).toEqual([{ at: 1_000_000, text: 'Closed "api"' }]);
  });

  it('a burst is said as one merged message at the next slot, in order, nothing lost', () => {
    const { a, said } = harness();
    a.say('Closed "api".');
    vi.advanceTimersByTime(100);
    a.say('Closed "web".');
    vi.advanceTimersByTime(100);
    a.say('Ctrl+W closes a desktop');
    expect(said).toHaveLength(1);
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS - 201);
    expect(said).toHaveLength(1);
    vi.advanceTimersByTime(1);
    expect(said).toEqual([
      { at: 1_000_000, text: 'Closed "api".' },
      { at: 1_000_000 + ANNOUNCE_INTERVAL_MS, text: 'Closed "web". Ctrl+W closes a desktop.' }
    ]);
  });

  it('the rate: 50 messages over 10s are never two emissions within 2s, and every one is said', () => {
    const { a, said } = harness();
    for (let i = 0; i < 50; i++) {
      a.say(`message ${i}`);
      vi.advanceTimersByTime(200);
    }
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    for (let i = 1; i < said.length; i++) {
      expect(said[i].at - said[i - 1].at).toBeGreaterThanOrEqual(ANNOUNCE_INTERVAL_MS);
    }
    expect(said.length).toBeLessThanOrEqual(6);
    const all = said.map((s) => s.text).join(' ');
    for (let i = 0; i < 50; i++) expect(all).toContain(`message ${i}.`);
  });

  it('a quiet spell resets the clock: a message 2s after the last is said at once', () => {
    const { a, said } = harness();
    a.say('one');
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    a.say('two');
    expect(said.map((s) => s.text)).toEqual(['one.', 'two.']);
  });

  it('a topic keeps only its latest queued value: the filter count is one fact that changed', () => {
    const { a, said } = harness();
    a.say('4 matches for "d".', 'filter');
    a.say('Closed "api".');
    a.say('2 matches for "de".', 'filter');
    a.say('1 match for "dev".', 'filter');
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    expect(said.map((s) => s.text)).toEqual(['4 matches for "d".', 'Closed "api". 1 match for "dev".']);
  });

  it('the same words again are still announced (a live region ignores an unchanged text)', () => {
    const { a, said } = harness();
    a.say('Nothing matches "zzz".');
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    a.say('Nothing matches "zzz".');
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    a.say('Nothing matches "zzz".');
    expect(said.map((s) => s.text)).toEqual(['Nothing matches "zzz".', 'Nothing matches "zzz". ', 'Nothing matches "zzz".']);
  });

  it('identical messages in one batch are said once; blanks are ignored', () => {
    const { a, said } = harness();
    a.say('first');
    a.say('Ctrl+W closes a desktop.');
    a.say('   ');
    a.say('Ctrl+W closes a desktop.');
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    expect(said.map((s) => s.text)).toEqual(['first.', 'Ctrl+W closes a desktop.']);
  });

  it('reset drops the queue and the clock', () => {
    const { a, said } = harness();
    a.say('one');
    a.say('two');
    a.reset();
    vi.advanceTimersByTime(ANNOUNCE_INTERVAL_MS);
    expect(said.map((s) => s.text)).toEqual(['one.']);
    a.say('three');
    expect(said.map((s) => s.text)).toEqual(['one.', 'three.']);
  });
});
