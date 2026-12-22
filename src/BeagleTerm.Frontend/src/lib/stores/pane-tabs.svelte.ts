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
 * What a group HOLDS is mostly not recorded here: the panels are the surfaces and widget panels themselves, and a
 * peeled-out panel is its own `panel` process row. Only the choices about them are — and which processes of their
 * own (a browser page, a viewer, an agent chat) the user folded in as tabs (`procs`): that is a placement, like a
 * pane's or the dock's, so it is recorded with the group. A process is folded into one pane at most.
 */
import { flushSync } from 'svelte';
import { on, send } from './messages';
import {
  activeTab, CLI_TAB, EMPTY_RECORD, foldProcess, forgetTab, isEmptyRecord, MAX_GROUPS, nextTab, parseRecord, selectTab,
  seeTabs, surfaceTabKey, unfoldProcess, type PaneTabsRecord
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

  /** The pane a process is folded into on a desktop, or null. */
  function foldedHostOf(desktopId: string, processId: string): string | null {
    for (const [host, r] of Object.entries(byDesktop[desktopId] ?? {})) if (r.procs?.includes(processId)) return host;
    return null;
  }

  return {
    /** Whether a process is drawn as a pane's tab (and so is no pane of its own, and never the front). */
    isFolded: (desktopId: string, processId: string): boolean => foldedHostOf(desktopId, processId) !== null,
    foldedHostOf,
    /** The processes folded into a pane, oldest first. */
    foldedOf(desktopId: string, host: string): readonly string[] {
      return byDesktop[desktopId]?.[host]?.procs ?? [];
    },
    /** Folds a process into a pane's group (out of any other it was in), in front when `select`. */
    fold(desktopId: string, host: string, processId: string, opts: { select: boolean }) {
      if (host === processId) return;
      const was = foldedHostOf(desktopId, processId);
      if (was && was !== host) change(desktopId, was, (r) => unfoldProcess(r, processId));
      change(desktopId, host, (r) => foldProcess(r, processId, opts.select));
      flushSync();
    },
    /** Lets a folded process go (it is a pane of its own again). Returns the pane it was folded into, or null. */
    unfold(desktopId: string, processId: string): string | null {
      const host = foldedHostOf(desktopId, processId);
      if (host && change(desktopId, host, (r) => unfoldProcess(r, processId))) flushSync();
      return host;
    },
    /** A process left the desktop: out of the group it was folded into, and its own group (if it held one) goes. */
    processLeft(desktopId: string, processId: string) {
      const host = foldedHostOf(desktopId, processId);
      if (host) change(desktopId, host, (r) => unfoldProcess(r, processId));
      present.get(desktopId)?.delete(processId);
      if (byDesktop[desktopId]?.[processId]) write(desktopId, processId, EMPTY_RECORD);
      flushSync();
    },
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
    /** Whether a pane is a tab group now: drawn holding a panel, or holding a folded process. */
    hasTabs(desktopId: string, host: string): boolean {
      return (present.get(desktopId)?.get(host)?.length ?? 0) > 1 || (byDesktop[desktopId]?.[host]?.procs?.length ?? 0) > 0;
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
