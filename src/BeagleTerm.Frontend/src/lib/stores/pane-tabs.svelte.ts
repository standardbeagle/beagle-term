/**
 * Each pane's tab group (utils/pane-tabs.ts for the rules, model `pane-tabs`): which tab is in front, and
 * which panel tabs the pane has already seen — so a panel newly posted takes the pane, and one the user has
 * already met (a re-post, a reload) leaves the front where the user put it.
 *
 * The user's arrangement of a desktop, so it lives where the desktop's layout lives — the daemon that owns
 * the desktop — as one desktop attachment (kind `pane-tabs`, one per desktop), and every window shows the
 * same tabs. A window never writes its copy: it shows its own change at once and sends the CHANGE
 * (`desktop:changePaneTabs`); the owner applies it to what it holds and announces the result (`desktop.changed`,
 * op `paneTabs`). While a change of its own is unanswered the window keeps showing its own; the newest the owner
 * said (`seq`) takes over when none is. Never the DOM (`no-dom-state`). A pane with no record is the default:
 * the CLI in front, nothing seen.
 *
 * What a group HOLDS is mostly not recorded here: the panels are the surfaces and widget panels themselves, and a
 * peeled-out panel is its own `panel` process row. Only the choices about them are — and which processes of their
 * own (a browser page, a viewer, an agent chat) the user folded in as tabs (`procs`): that is a placement, like a
 * pane's or the dock's, so it is recorded with the group. A process is folded into one pane at most.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { on } from './messages';
import { tryRequest } from './rpc';
import { notificationStore } from './notifications.svelte';
import {
  activeTab, applyPaneTabsChange, CLI_TAB, EMPTY_RECORD, isEmptyRecord, MAX_GROUPS, nextTab, parseRecord,
  surfaceTabKey, type PaneTabGroups, type PaneTabsChange, type PaneTabsRecord
} from '$lib/utils/pane-tabs';

export const PANE_TABS_KIND = 'pane-tabs';

type Groups = PaneTabGroups;
const NONE: Groups = {};

/** A desktop's groups as its owner holds them: `seq` only grows, so the newest heard wins in any order. */
export interface PaneTabsState {
  seq: number;
  groups: unknown;
}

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

const seqOf = (payload: unknown): number => {
  const seq = payload && typeof payload === 'object' ? (payload as { seq?: unknown }).seq : undefined;
  return typeof seq === 'number' ? seq : 0;
};

export interface PaneTabsDeps {
  /** Sends one change to the desktop's owner. Its answer, or null when the owner did not take it. */
  change(desktopId: string, change: PaneTabsChange): Promise<PaneTabsState | null>;
}

async function sendChange(desktopId: string, change: PaneTabsChange): Promise<PaneTabsState | null> {
  const outcome = await tryRequest<PaneTabsState>('desktop:changePaneTabs', { desktopId, change });
  if (outcome.ok) return outcome.value;
  // The same rule as any layout write (layout-commands): a write that did not land is said, a dropped link and an
  // older daemon that keeps no tabs are not.
  if (outcome.error.code === 'backend' && (outcome.error.payload as { reason?: unknown } | undefined)?.reason !== 'unsupported') {
    notificationStore.showToast('Desktop layout not saved', `${outcome.error.message}. This change may be gone after a reload.`,
      'warning', { groupKey: 'layout:not-saved' });
  }
  return null;
}

export function createPaneTabs(deps: PaneTabsDeps = { change: sendChange }) {
  let byDesktop = $state<Record<string, Groups>>({});
  /** What each desktop's owner last said (newest `seq`), and how many of this window's changes are unanswered. */
  const owner = new Map<string, { seq: number; groups: Groups }>();
  const pending = new Map<string, number>();
  /** What each pane holds right now, as its group last reported it (desktopId → host → keys). Not recorded. */
  // Reactive: what a pane holds decides how its terminal is drawn (hasTabs), also when no record changes.
  const present = new SvelteMap<string, readonly string[]>();
  /** How often the user picked a tab here. Not reactive: only compared with an earlier reading. */
  let picks = 0;
  const at = (desktopId: string, host: string) => `${desktopId}\n${host}`;

  const recordOf = (desktopId: string, host: string): PaneTabsRecord => byDesktop[desktopId]?.[host] ?? EMPTY_RECORD;

  function show(desktopId: string, groups: Groups) {
    const copy = { ...byDesktop };
    if (Object.keys(groups).length === 0) delete copy[desktopId];
    else copy[desktopId] = groups;
    byDesktop = copy;
  }

  /** Keeps what the owner said unless something newer was already heard. */
  function heard(desktopId: string, seq: number, groups: Groups): boolean {
    if (seq < (owner.get(desktopId)?.seq ?? 0)) return false;
    owner.set(desktopId, { seq, groups });
    return true;
  }

  /** Shows the owner's copy, unless a change of this window's own is still on its way. */
  function settle(desktopId: string) {
    const said = owner.get(desktopId);
    if (!said || pending.get(desktopId)) return;
    show(desktopId, said.groups);
    flushSync();
  }

  function change(desktopId: string, op: PaneTabsChange): boolean {
    const prior = byDesktop[desktopId] ?? NONE;
    const next = applyPaneTabsChange(prior, op);
    if (next === prior) return false;
    show(desktopId, next);
    pending.set(desktopId, (pending.get(desktopId) ?? 0) + 1);
    void deps.change(desktopId, op).then((said) => {
      pending.set(desktopId, (pending.get(desktopId) ?? 1) - 1);
      // Not taken (a dropped link, an older daemon): the window keeps what it shows.
      if (!said) return;
      heard(desktopId, seqOf(said), parsePaneTabs(said));
      settle(desktopId);
    });
    return true;
  }

  // A surface the daemon removed is gone: posted again, it is a new panel and takes its pane again. Subscribed at
  // the first pane drawn, not as the module loads (desktop-restore imports this, and loads before the bus).
  let subscribed = false;
  function subscribe() {
    if (subscribed) return;
    subscribed = true;
    on<{ id?: unknown; ownerProcessId?: unknown }>('surface:removed', (p) => {
      if (typeof p?.id !== 'string' || typeof p?.ownerProcessId !== 'string') return;
      const key = surfaceTabKey(p.ownerProcessId, p.id);
      for (const desktopId of Object.keys(byDesktop)) change(desktopId, { type: 'forgetKey', key });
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
      if (change(desktopId, { type: 'fold', host, processId, select: opts.select })) flushSync();
    },
    /** Lets a folded process go (it is a pane of its own again). Returns the pane it was folded into, or null. */
    unfold(desktopId: string, processId: string): string | null {
      const host = foldedHostOf(desktopId, processId);
      if (host && change(desktopId, { type: 'unfold', processId })) flushSync();
      return host;
    },
    /** A process left the desktop: out of the group it was folded into, and its own group (if it held one) goes. */
    processLeft(desktopId: string, processId: string) {
      present.delete(at(desktopId, processId));
      change(desktopId, { type: 'drop', processId });
      flushSync();
    },
    /**
     * The pane was drawn holding `keys` (the CLI first, then its panels): a panel it has not seen before
     * takes the front. Returns the tab in front.
     */
    see(desktopId: string, host: string, keys: readonly string[]): string {
      subscribe();
      const held = present.get(at(desktopId, host));
      if (!held || held.join('\n') !== keys.join('\n')) present.set(at(desktopId, host), [...keys]);
      change(desktopId, { type: 'see', host, keys: [...keys] });
      return activeTab(recordOf(desktopId, host), keys);
    },
    /** The pane's tab row went away (unmounted, or drawn for another pane): it holds nothing anyone can switch to. */
    gone(desktopId: string, host: string) {
      present.delete(at(desktopId, host));
    },
    /** Whether the pane has held this panel before: it is no new one. */
    knows: (desktopId: string, host: string, key: string): boolean => recordOf(desktopId, host).known.includes(key),
    /** The tab a pane shows, given what it holds. */
    active(desktopId: string | null | undefined, host: string | null | undefined, keys: readonly string[]): string {
      if (!desktopId || !host) return CLI_TAB;
      return activeTab(recordOf(desktopId, host), keys);
    },
    /** Brings a tab to the front of its pane. `byUser` false: a script or a program did, which is no pick of the user's. */
    select(desktopId: string, host: string, key: string, byUser = true) {
      if (!change(desktopId, { type: 'select', host, key })) return;
      if (byUser) picks++;
      flushSync();
    },
    /** Grows with every tab the user picks in this window, so going to another tab and back is seen too. */
    picks: (): number => picks,
    /** The next (or previous) tab of a pane to the front. False when the pane has no tabs to move between. */
    cycle(desktopId: string, host: string, step: 1 | -1 = 1): boolean {
      const keys = present.get(at(desktopId, host)) ?? [];
      if (keys.length < 2) return false;
      const to = nextTab(keys, activeTab(recordOf(desktopId, host), keys), step);
      change(desktopId, { type: 'select', host, key: to });
      picks++;
      flushSync();
      return true;
    },
    /** A panel tab closed for good (its ×, its panel removed): forgotten, and no longer in front. */
    forget(desktopId: string, host: string, key: string) {
      if (change(desktopId, { type: 'forget', host, key })) flushSync();
    },
    /** Whether a pane is a tab group now: drawn holding a panel, or holding a folded process. */
    hasTabs(desktopId: string, host: string): boolean {
      return (present.get(at(desktopId, host))?.length ?? 0) > 1 || (byDesktop[desktopId]?.[host]?.procs?.length ?? 0) > 0;
    },
    /** The keys a pane holds, as it last reported them. */
    tabsOf(desktopId: string, host: string): readonly string[] {
      return present.get(at(desktopId, host)) ?? [];
    },
    /** The owner announced a desktop's groups (another window's change, or this one's). */
    announced(desktopId: string, said: PaneTabsState) {
      if (heard(desktopId, seqOf(said), parsePaneTabs(said))) settle(desktopId);
    },
    /** A desktop's recorded choices, from its listed attachments (restore, or a re-list). Nothing is written back. */
    restore(desktopId: string, attachments: ReadonlyArray<{ kind: string; payload?: unknown }>) {
      const row = attachments.find((a) => a.kind === PANE_TABS_KIND);
      // No row: nothing is recorded. The newest seq heard stays, so a late older answer is not taken for news.
      const seq = row ? seqOf(row.payload) : (owner.get(desktopId)?.seq ?? 0);
      if (heard(desktopId, seq, row ? parsePaneTabs(row.payload) : {})) settle(desktopId);
    },
    /** Test seam. */
    reset() {
      byDesktop = {};
      owner.clear();
      pending.clear();
      present.clear();
    }
  };
}

export const paneTabs = createPaneTabs();
