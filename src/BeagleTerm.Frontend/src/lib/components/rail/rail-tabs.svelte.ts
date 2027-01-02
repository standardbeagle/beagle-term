import { onMount } from 'svelte';
import { railStore } from '$lib/stores/rail.svelte';
import { onConnectionChange, send } from '$lib/stores/messages';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import {
  RAIL_HOME_TAB, RAIL_PREF_TABS, arrangeRail, moveTab, noArrangement, orderTabs, parseArrangement, resetArrangement, setTabHidden,
  type RailArrangement
} from '$lib/utils/rail-arrange';
import type { RailLens } from './LensTabs.svelte';

/** The user's arrangement of the rail's tabs (rail-arrange.ts): which are in the bar, in what order, and its saving. */
export function createRailTabs(bar: {
  readonly lenses: RailLens[];
  /** The open tab. */
  readonly selected: string;
  select(id: string): void;
  /** Aborted when the sidebar goes. */
  signal: AbortSignal;
}) {
  let arrangement = $state<RailArrangement>(noArrangement());
  /** What the user did before the saved arrangement arrived: done again to that one, and only then saved. */
  let early: ((arr: RailArrangement) => RailArrangement)[] = [];
  let arrangementLoad: 'loading' | 'loaded' | 'failed' = 'loading';
  const arranged = $derived(arrangeRail(bar.lenses, arrangement, { selected: bar.selected, needsUser: (t) => !!t.count }));

  function arrange(edit: (arr: RailArrangement) => RailArrangement) {
    arrangement = edit(arrangement);
    if (arrangementLoad === 'loaded') return saveArrangement();
    early.push(edit);
    if (arrangementLoad === 'failed') loadArrangement();
  }

  function saveArrangement() {
    send('ui:pref:set', { key: RAIL_PREF_TABS, value: JSON.stringify(arrangement) });
  }

  function loadArrangement() {
    arrangementLoad = 'loading';
    void loadUiPrefs([RAIL_PREF_TABS], (_key, value) => {
      arrangementLoad = 'loaded';
      arrangement = early.reduce((arr, edit) => edit(arr), parseArrangement(value));
      if (early.length > 0) saveArrangement();
      early = [];
    }, { signal: bar.signal, label: 'sidebar-tabs' }).then((ok) => { if (!ok) arrangementLoad = 'failed'; });
  }

  // What was done while the saved arrangement could not be read is on screen and not saved: read it once the wire is back.
  onMount(() => onConnectionChange(({ status }) => {
    if (status === 'connected' && arrangementLoad === 'failed' && early.length > 0) loadArrangement();
  }));

  function hideTab(id: string, hidden: boolean) {
    arrange((arr) => setTabHidden(arr, id, hidden));
    if (!hidden) return;
    // The open tab is always in the bar, so hiding it goes to the desktops.
    if (bar.selected === id) bar.select(RAIL_HOME_TAB);
    const tab = bar.lenses.find((l) => l.id === id);
    if (tab?.count) railStore.notice(`${tab.label} will stay visible until you’ve dealt with the waiting items.`);
  }

  /** One step past the tab the user sees beside it: in the bar one that is shown, in the panel any. */
  function stepTab(id: string, step: 1 | -1, where: 'bar' | 'panel') {
    const all = bar.lenses;
    const known = all.map((l) => l.id);
    const now = { selected: bar.selected, needsUser: (t: RailLens) => !!t.count };
    // Asked of the arrangement it is done to: a saved one that arrives later can hide another neighbour.
    const seenIn = (arr: RailArrangement) => (where === 'panel' ? all : arrangeRail(all, arr, now).shown);
    arrange((arr) => moveTab(known, arr, id, step, seenIn(arr).map((l) => l.id)));
    const among = seenIn(arrangement);
    const at = orderTabs(among, arrangement).findIndex((l) => l.id === id);
    railStore.say(`${among.find((l) => l.id === id)?.label} moved to position ${at + 1} of ${among.length}.`);
  }

  return {
    get shown() { return arranged.shown; },
    get more() { return arranged.more; },
    get arrangement() { return arrangement; },
    load: loadArrangement,
    hide: hideTab,
    step: stepTab,
    reset() { arrange((arr) => resetArrangement(bar.lenses.map((l) => l.id), arr)); }
  };
}
