import { describe, it, expect } from 'vitest';
import type { TerminalActivity } from './inbox-model';
import { toCard, type TerminalCard } from './terminals-model';
import {
  COLLAPSED_STORAGE_KEY,
  DEFAULT_COLLAPSED,
  loadCollapsed,
  loadViewMode,
  nextOrder,
  RESORT_INTERVAL_MS,
  saveCollapsed,
  saveViewMode,
  sectionOf,
  sectionsOf
} from './terminal-sections';

const NOW = Date.parse('2026-12-07T12:00:00Z');

function act(over: Partial<TerminalActivity> = {}): TerminalActivity {
  return {
    processId: 'p-1',
    sessionManagerId: 'sm-1',
    hostKey: 'local',
    via: null,
    state: 'idle',
    background: false,
    evidence: null,
    title: null,
    agent: null,
    lastOutputAt: null,
    outcome: null,
    since: NOW - 60_000,
    project: null,
    ...over
  };
}

const card = (over: Partial<TerminalActivity>, now = NOW, reachable = true): TerminalCard => toCard(act(over), now, reachable);

function memStore(): Storage {
  const m = new Map<string, string>();
  return {
    getItem: (k: string) => m.get(k) ?? null,
    setItem: (k: string, v: string) => void m.set(k, v)
  } as Storage;
}

const ids = (cards: TerminalCard[]) => sectionsOf(nextOrder(null, cards, NOW), cards).map((s) => [s.id, s.cards.map((c) => c.processId)]);

describe('Terminals sections', () => {
  it('puts an agent the daemon has no state for under No status, not Idle', () => {
    const cards = [
      card({ processId: 'p-unknown', agent: 'claude', state: 'unknown' }),
      card({ processId: 'p-idle', agent: 'claude' }),
      card({ processId: 'p-shell', state: 'unknown' })
    ];
    const at = new Map(ids(cards) as [string, string[]][]);
    expect(at.get('no-status')).toEqual(['p-unknown']);
    expect([...at.get('idle')!].sort()).toEqual(['p-idle', 'p-shell']);
  });

  it('sections by the shared activity vocabulary', () => {
    expect(sectionOf('needs-input')).toBe('needs-you');
    expect(sectionOf('working')).toBe('working');
    expect(sectionOf('stalled')).toBe('working');
    expect(sectionOf('ready')).toBe('idle');
    expect(sectionOf('disconnected')).toBe('ended');
  });

  it('puts each card in its section, sections in order, and hides empty ones', () => {
    const cards = [
      card({ processId: 'idle', state: 'idle' }),
      card({ processId: 'ask', state: 'needs-input' }),
      card({ processId: 'busy', state: 'working', lastOutputAt: NOW - 1000 }),
      card({ processId: 'stuck', state: 'working', lastOutputAt: NOW - 10 * 60_000, quiet: { since: NOW - 10 * 60_000 } }),
      card({ processId: 'gone', state: 'idle' }, NOW, false)
    ];
    expect(ids(cards)).toEqual([
      ['needs-you', ['ask']],
      ['working', ['busy', 'stuck']],
      ['idle', ['idle']],
      ['ended', ['gone']]
    ]);
    // A stalled card is in Working and keeps its own state for the badge.
    const working = sectionsOf(nextOrder(null, cards, NOW), cards).find((s) => s.id === 'working')!;
    expect(working.cards.map((c) => c.state)).toEqual(['working', 'stalled']);
    expect(ids([card({ processId: 'a' })])).toEqual([['idle', ['a']]]);
  });

  it('orders a section by most recent activity, with the process id as a stable tie-break', () => {
    const cards = [
      card({ processId: 'old', since: NOW - 600_000 }),
      card({ processId: 'b', since: NOW - 60_000 }),
      card({ processId: 'a', since: NOW - 60_000 }),
      card({ processId: 'spoke', since: NOW - 600_000, lastOutputAt: NOW - 5_000 })
    ];
    expect(ids(cards)).toEqual([['idle', ['spoke', 'a', 'b', 'old']]]);
  });

  it('orders by what the daemon says, not by when the page first saw a listing', () => {
    // A listing's terminals all "began" when the page loaded: their last output decides.
    const cards = [
      card({ processId: 'x', since: NOW, lastOutputAt: NOW - 3_600_000 }),
      card({ processId: 'y', since: NOW, lastOutputAt: NOW - 60_000 }),
      card({ processId: 'z', since: NOW, outcome: { at: NOW - 120_000, said: null, kind: 'finished' } })
    ];
    expect(ids(cards)).toEqual([['idle', ['y', 'z', 'x']]]);
  });
});

describe('the order does not jump', () => {
  const a = (last: number) => card({ processId: 'a', state: 'working', lastOutputAt: NOW - last });
  const b = (last: number) => card({ processId: 'b', state: 'working', lastOutputAt: NOW - last });

  it('keeps the order through output until the interval passes', () => {
    const first = nextOrder(null, [a(1000), b(2000)], NOW);
    expect(first.order).toEqual(['a', 'b']);
    // b prints: within the interval nothing moves.
    const soon = nextOrder(first, [a(1000), b(0)], NOW + 1000);
    expect(soon).toBe(first);
    // After the interval it re-sorts.
    const later = nextOrder(soon, [a(1000 + RESORT_INTERVAL_MS), b(0)], NOW + RESORT_INTERVAL_MS);
    expect(later.order).toEqual(['b', 'a']);
  });

  it('re-sorts at once when a card changes section: one that starts asking moves to the top', () => {
    const c = card({ processId: 'c', state: 'idle', since: NOW - 900_000 });
    const first = nextOrder(null, [a(1000), b(2000), c], NOW);
    expect(first.order).toEqual(['a', 'b', 'c']);
    const asking = card({ processId: 'c', state: 'needs-input', since: NOW + 500 });
    const next = nextOrder(first, [a(1000), b(2000), asking], NOW + 500);
    expect(sectionsOf(next, [a(1000), b(2000), asking]).map((s) => s.id)).toEqual(['needs-you', 'working']);
    expect(next.order[0]).toBe('c');
  });

  it('re-sorts when a card comes or goes', () => {
    const first = nextOrder(null, [a(1000)], NOW);
    expect(nextOrder(first, [a(1000), b(0)], NOW + 10).order).toEqual(['b', 'a']);
    expect(nextOrder(first, [], NOW + 10).order).toEqual([]);
  });

  it('holds everything while a finger is on the list, then catches up', () => {
    const c = card({ processId: 'c', state: 'idle' });
    const first = nextOrder(null, [a(1000), b(2000), c], NOW);
    const asking = card({ processId: 'c', state: 'needs-input' });
    const fresh = card({ processId: 'd', state: 'working', lastOutputAt: NOW });
    const held = nextOrder(first, [a(1000), b(0), asking, fresh], NOW + 60_000, { hold: true });
    // Nothing moved; the new card went to the end of its own section.
    expect(held.order).toEqual(['a', 'b', 'd', 'c']);
    expect(held.sectionOf.get('c')).toBe('idle');
    const released = nextOrder(held, [a(1000), b(0), asking, fresh], NOW + 60_000);
    expect(released.order[0]).toBe('c');
  });
});

describe('collapsed sections and the view are remembered on this device', () => {
  it('starts with Ended collapsed and the rest open', () => {
    expect(loadCollapsed(memStore())).toEqual(DEFAULT_COLLAPSED);
    expect(DEFAULT_COLLAPSED.ended).toBe(true);
  });

  it('remembers what the user opened and closed', () => {
    const store = memStore();
    saveCollapsed({ ...DEFAULT_COLLAPSED, ended: false, idle: true }, store);
    expect(loadCollapsed(store)).toEqual({ ...DEFAULT_COLLAPSED, ended: false, idle: true });
  });

  it('reads a damaged value as the defaults', () => {
    const store = memStore();
    store.setItem(COLLAPSED_STORAGE_KEY, '{not json');
    expect(loadCollapsed(store)).toEqual(DEFAULT_COLLAPSED);
    store.setItem(COLLAPSED_STORAGE_KEY, JSON.stringify({ idle: 'yes', working: true }));
    expect(loadCollapsed(store)).toEqual({ ...DEFAULT_COLLAPSED, working: true });
  });

  it('remembers by state or by project, by state by default', () => {
    const store = memStore();
    expect(loadViewMode(store)).toBe('state');
    saveViewMode('project', store);
    expect(loadViewMode(store)).toBe('project');
    expect(loadViewMode(null)).toBe('state');
  });
});
