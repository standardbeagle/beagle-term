import { describe, expect, it } from 'vitest';
import { arrangeRail, moveTab, noArrangement, orderTabs, parseArrangement, resetArrangement, setTabHidden, type RailArrangement } from './rail-arrange';

const IDS = ['inbox', 'sessions', 'projects', 'backlog', 'fleet'];
const TABS = IDS.map((id) => ({ id }));
const idsOf = (tabs: { id: string }[]) => tabs.map((t) => t.id);
const quiet = { selected: 'sessions', needsUser: () => false };
const view = (arr: RailArrangement, now: Partial<typeof quiet> & { needs?: string } = {}) => {
  const r = arrangeRail(TABS, arr, { selected: now.selected ?? 'sessions', needsUser: (t) => t.id === now.needs });
  return { shown: idsOf(r.shown), more: idsOf(r.more) };
};

describe('the rail with nothing arranged', () => {
  it('is the app\'s own order, with nothing under More', () => {
    expect(view(noArrangement())).toEqual({ shown: IDS, more: [] });
  });
});

describe('hiding', () => {
  const arr = ['inbox', 'projects', 'backlog', 'fleet'].reduce((a, id) => setTabHidden(a, id, true), noArrangement());

  it('puts the tab under More and never loses one', () => {
    expect(view(arr)).toEqual({ shown: ['sessions'], more: ['inbox', 'projects', 'backlog', 'fleet'] });
  });

  it('brings the Inbox back, at its place, while something needs the user', () => {
    expect(view(arr, { needs: 'inbox' })).toEqual({ shown: ['inbox', 'sessions'], more: ['projects', 'backlog', 'fleet'] });
  });

  it('shows a hidden tab while it is the open one', () => {
    expect(view(arr, { selected: 'fleet' }).shown).toEqual(['sessions', 'fleet']);
  });

  it('cannot hide the desktops, not even from a saved text', () => {
    expect(setTabHidden(noArrangement(), 'sessions', true).hidden).toEqual([]);
    expect(parseArrangement('{"hidden":["sessions","fleet"]}').hidden).toEqual(['fleet']);
    expect(view({ order: [], hidden: ['sessions'] }).shown).toContain('sessions');
  });

  it('every choice of hidden tabs, open tab and need shows all tabs exactly once', () => {
    for (let mask = 0; mask < 32; mask++) {
      const hidden = IDS.filter((_, i) => mask & (1 << i));
      for (const selected of IDS) for (const needs of [undefined, 'inbox']) {
        const v = view({ order: [], hidden }, { selected, needs });
        expect([...v.shown, ...v.more].sort()).toEqual([...IDS].sort());
        expect(v.shown).toContain(selected);
        expect(v.shown).toContain('sessions');
      }
    }
  });
});

describe('moving', () => {
  it('trades places with the next tab the user sees, over one under More', () => {
    const arr = setTabHidden(noArrangement(), 'projects', true);
    const moved = moveTab(IDS, arr, 'sessions', 1, view(arr).shown);
    expect(view(moved).shown).toEqual(['inbox', 'backlog', 'sessions', 'fleet']);
    expect(view(moveTab(IDS, moved, 'sessions', -1, view(moved).shown)).shown).toEqual(['inbox', 'sessions', 'backlog', 'fleet']);
  });

  it('and back again is the arrangement it was, the hidden tabs in their places too', () => {
    const arr = { order: ['inbox', 'sessions', 'old', 'projects', 'backlog', 'fleet'], hidden: ['projects', 'old'] };
    const seen = view(arr).shown;
    for (const [id, step] of [['sessions', 1], ['backlog', -1], ['inbox', 1]] as const)
      expect(moveTab(IDS, moveTab(IDS, arr, id, step, seen), id, step === 1 ? -1 : 1, seen)).toEqual(arr);
  });

  it('changes nothing at an end', () => {
    const arr = noArrangement();
    expect(moveTab(IDS, arr, 'inbox', -1, IDS)).toBe(arr);
    expect(moveTab(IDS, arr, 'fleet', 1, IDS)).toBe(arr);
  });
});

describe('a release that adds or removes a tab', () => {
  it('hiding only a tab that is gone hides nothing else, and the choice is kept for its return', () => {
    const arr = setTabHidden(noArrangement(), 'backlog', true);
    const later = TABS.filter((t) => t.id !== 'backlog');
    expect(arrangeRail(later, arr, quiet).more).toEqual([]);
    const moved = moveTab(idsOf(later), arr, 'fleet', -1, idsOf(later));
    expect(moved.hidden).toEqual(['backlog']);
    expect(idsOf(orderTabs(later, moved))).toEqual(['inbox', 'sessions', 'fleet', 'projects']);
  });

  it('moving a tab keeps the place of one this release does not know', () => {
    const arr = { order: ['sessions', 'old', 'inbox', 'projects', 'backlog', 'fleet'], hidden: ['old'] };
    expect(moveTab(IDS, arr, 'inbox', -1, IDS).order).toEqual(['inbox', 'old', 'sessions', 'projects', 'backlog', 'fleet']);
  });

  it('a reset brings every tab back, and keeps what was put away of one that is gone', () =>
    expect(resetArrangement(IDS, { order: ['fleet', 'old', 'inbox'], hidden: ['fleet', 'old'] })).toEqual({ order: [], hidden: ['old'] }));

  it('shows a new tab after the one it stands after in the app\'s own order', () => {
    expect(idsOf(orderTabs(TABS, { order: ['fleet', 'sessions', 'inbox', 'backlog'], hidden: [] })))
      .toEqual(['fleet', 'sessions', 'projects', 'inbox', 'backlog']);
  });
});

describe('what was saved', () => {
  it.each([null, '', 'x', 'null', '[]', '7', '{"order":4,"hidden":{}}'])('reads %j as the app\'s own arrangement', (raw) =>
    expect(parseArrangement(raw)).toEqual(noArrangement()));
  it('drops what is not an id, and repeats', () =>
    expect(parseArrangement('{"order":["fleet",3,"fleet",""],"hidden":["inbox","inbox"]}')).toEqual({ order: ['fleet'], hidden: ['inbox'] }));
  it('comes back as it was', () => {
    const arr = moveTab(IDS, setTabHidden(noArrangement(), 'fleet', true), 'inbox', 1, IDS);
    expect(parseArrangement(JSON.stringify(arr))).toEqual(arr);
  });
});
