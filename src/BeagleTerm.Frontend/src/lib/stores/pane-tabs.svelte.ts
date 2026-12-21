/**
 * Each pane's tab group (utils/pane-tabs.ts for the rules, model `pane-tabs`): which tab is in front, and
 * which panel tabs the pane has already seen — so a panel newly posted takes the pane, and one the user has
 * already met (a re-post, a reload) leaves the front where the user put it.
 *
 * The user's arrangement of a desktop, so it lives where the desktop's layout lives — the daemon that owns
 * the desktop — as one desktop attachment (kind `pane-tabs`, one per desktop, a binding like the pane
 * layout's), and survives a reload, a desktop switch and a second window. Never the DOM (`no-dom-state`).
 * A pane with no record is the default: the CLI in front, nothing seen.
 *
 * What a group HOLDS is never recorded here: the panels are the surfaces and widget panels themselves, and a
 * peeled-out panel is its own `panel` process row. Only the choices about them are.
 */
import { flushSync } from 'svelte';
import { on, send } from './messages';
import {
  activeTab, CLI_TAB, EMPTY_RECORD, forgetTab, isEmptyRecord, MAX_GROUPS, nextTab, parseRecord, selectTab, seeTabs,
  surfaceTabKey, type PaneTabsRecord
} from '$lib/utils/pane-tabs';

export const PANE_TABS_KIND = 'pane-tabs';
export const paneTabsAttachmentId = (desktopId: string) => `pane-tabs:${desktopId}`;

type Groups = Record<string, PaneTabsRecord>;

/** A recorded payload as its groups; anything unreadable is left out. */
export function parsePaneTabs(payload: unknown): Groups {
  const out: Groups = {};
  const groups = payload && typeof payload === 'object' ? (payload as { groups?: unknown }).groups : undefined;
  if (!groups || typeof groups !== 'object') return out;
  for (const [host, raw] of Object.entries(groups as Record<string, unknown>).slice(-MAX_GROUPS)) {
    const rec = parseRecord(raw);
    if (host && rec && !isEmptyRecord(rec)) out[host] = rec;
  }
  return out;
}

export interface PaneTabsDeps {
  send(type: string, payload: Record<string, unknown>): void;
}

export function createPaneTabs(deps: PaneTabsDeps = { send }) {
  let byDesktop = $state<Record<string, Groups>>({});
  /** What each pane holds right now, as its group last reported it (desktopId → host → keys). Not recorded. */
  const present = new Map<string, Map<string, string[]>>();

  const recordOf = (desktopId: string, host: string): PaneTabsRecord => byDesktop[desktopId]?.[host] ?? EMPTY_RECORD;

  function write(desktopId: string, host: string, next: PaneTabsRecord) {
    const groups = { ...(byDesktop[desktopId] ?? {}) };
    if (isEmptyRecord(next)) delete groups[host];
    else {
      delete groups[host];
      groups[host] = next;
    }
    const keys = Object.keys(groups);
    for (const old of keys.slice(0, Math.max(0, keys.length - MAX_GROUPS))) delete groups[old];
    const copy = { ...byDesktop };
    if (keys.length === 0) delete copy[desktopId];
    else copy[desktopId] = groups;
    byDesktop = copy;
    const id = paneTabsAttachmentId(desktopId);
    if (Object.keys(groups).length === 0) deps.send('desktop:forgetAttachment', { id });
    else deps.send('desktop:recordAttachment', { desktopId, id, kind: PANE_TABS_KIND, payload: { groups: $state.snapshot(groups) } });
  }

  function change(desktopId: string, host: string, update: (r: PaneTabsRecord) => PaneTabsRecord): boolean {
    const prior = recordOf(desktopId, host);
    const next = update(prior);
    if (next === prior) return false;
    write(desktopId, host, next);
    return true;
  }

  /** Every record that remembers `key`, on every desktop: the panel has left for good. */
  function forgetEverywhere(key: string) {
    for (const [desktopId, groups] of Object.entries(byDesktop))
      for (const host of Object.keys(groups)) change(desktopId, host, (r) => forgetTab(r, key));
  }

  // A surface the daemon removed is gone: posted again, it is a new panel and takes its pane again. Subscribed at
  // the first pane drawn, not as the module loads (desktop-restore imports this, and loads before the bus).
  let subscribed = false;
  function subscribe() {
    if (subscribed) return;
    subscribed = true;
    on<{ id?: unknown; ownerProcessId?: unknown }>('surface:removed', (p) => {
      if (typeof p?.id !== 'string' || typeof p?.ownerProcessId !== 'string') return;
      forgetEverywhere(surfaceTabKey(p.ownerProcessId, p.id));
      flushSync();
    });
  }

  return {
    /**
     * The pane was drawn holding `keys` (the CLI first, then its panels): a panel it has not seen before
     * takes the front. Returns the tab in front.
     */
    see(desktopId: string, host: string, keys: readonly string[]): string {
      subscribe();
      let byHost = present.get(desktopId);
      if (!byHost) present.set(desktopId, (byHost = new Map()));
      byHost.set(host, [...keys]);
      change(desktopId, host, (r) => seeTabs(r, keys));
      return activeTab(recordOf(desktopId, host), keys);
    },
    /** The tab a pane shows, given what it holds. */
    active(desktopId: string | null | undefined, host: string | null | undefined, keys: readonly string[]): string {
      if (!desktopId || !host) return CLI_TAB;
      return activeTab(recordOf(desktopId, host), keys);
    },
    /** Brings a tab to the front of its pane. */
    select(desktopId: string, host: string, key: string) {
      if (change(desktopId, host, (r) => selectTab(r, key))) flushSync();
    },
    /** The next (or previous) tab of a pane to the front. False when the pane has no tabs to move between. */
    cycle(desktopId: string, host: string, step: 1 | -1 = 1): boolean {
      const keys = present.get(desktopId)?.get(host) ?? [];
      if (keys.length < 2) return false;
      const to = nextTab(keys, activeTab(recordOf(desktopId, host), keys), step);
      change(desktopId, host, (r) => selectTab(r, to));
      flushSync();
      return true;
    },
    /** A panel tab closed for good (its ×, its panel removed): forgotten, and no longer in front. */
    forget(desktopId: string, host: string, key: string) {
      if (change(desktopId, host, (r) => forgetTab(r, key))) flushSync();
    },
    /** The keys a pane holds, as it last reported them. */
    tabsOf(desktopId: string, host: string): readonly string[] {
      return present.get(desktopId)?.get(host) ?? [];
    },
    /** A pane that left the desktop for good: its record goes. */
    forgetHost(desktopId: string, host: string) {
      present.get(desktopId)?.delete(host);
      if (byDesktop[desktopId]?.[host]) {
        write(desktopId, host, EMPTY_RECORD);
        flushSync();
      }
    },
    /** A desktop's recorded choices, from its restored attachments. Nothing is written back. */
    restore(desktopId: string, attachments: ReadonlyArray<{ kind: string; payload?: unknown }>) {
      const row = attachments.find((a) => a.kind === PANE_TABS_KIND);
      const groups = row ? parsePaneTabs(row.payload) : {};
      const copy = { ...byDesktop };
      if (Object.keys(groups).length > 0) copy[desktopId] = groups;
      else if (desktopId in copy) delete copy[desktopId];
      else return;
      byDesktop = copy;
      flushSync();
    },
    /** Test seam. */
    reset() {
      byDesktop = {};
      present.clear();
    }
  };
}

export const paneTabs = createPaneTabs();
