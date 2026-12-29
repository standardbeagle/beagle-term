/**
 * The rail's own UI state (spec v11 §8): which desktops are expanded, which row has focus, where
 * focus came from, and the transient slot (A) — the Undo / Close toast and the one-time key
 * notices. Also the app's one `railGraph`, wired to the app's stores.
 *
 * None of this is in the DOM (no-dom-state): the Desktops lens can unmount when another lens is
 * selected and the rail can be collapsed, and expansion and the last focused row survive both.
 */
import { hostLabelOf } from '$lib/utils/host-name';
import { SvelteMap, SvelteSet } from 'svelte/reactivity';
import { flushSync } from 'svelte';
import { connectRailGraph, createRailGraph, type RailGraph, type RailGraphSources } from './rail-graph.svelte';
import { railSources } from './rail-sources';
import { desktopStore } from './desktop.svelte';
import { onDesktopEdit } from './desktop-edits';
import { sessionManagerStore } from './session-manager.svelte';
import { connectionStore, processConnectionKey } from './connection.svelte';
import { taskStore } from './tasks.svelte';
import { widgetPanelStore } from './widget-panels.svelte';
import { interruptions } from './interruptions.svelte';
import { turnIndex } from './turn-index.svelte';
import { processActivity } from './process-activity.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import type { RailNode } from '$lib/utils/rail-nodes';
import type { ChatSlotLike } from './rail-graph.svelte';
import { closeToastText, type Quiet } from '$lib/utils/rail-nodes';
import { STALL_AFTER_MS } from '$lib/utils/activity-state';
import { createActivityClock } from './activity-clock.svelte';
import { createAnnouncer } from '$lib/utils/rail-announcer';

/**
 * The clock child-row ages are read against. Ages are minutes at their finest, so it ticks every
 * 30s, and only while a tree that shows children holds it (reference counted, paused when hidden).
 */
export const railClock = createActivityClock(30_000);

/**
 * Whether a leaf has gone quiet (§2.4: stalled is drawn, not stored). A terminal or process says what its daemon decided
 * (`process:activity {quiet}`, ActivityQuiet.cs) — the daemon reads the agent's hooks, its background work and the
 * process tree before it calls silence a stall, and a window cannot: the output time it holds is as of the last frame.
 * An agent chat is the one thing whose session lives in this page, so it is judged here from its own `lastActivityAt`,
 * the same value its tab ring uses. Null when it is not quiet.
 */
export function quietOf(node: RailNode, now: number): Quiet | null {
  if (node.kind === 'agent') {
    const slot = railSources.slotsOf(node.desktopId).find((s) => s.id === node.slotId);
    if (!slot) return null;
    const at = slot.session.lastActivityAt;
    return now - at > STALL_AFTER_MS ? { since: at } : null;
  }
  if (node.kind === 'process' || node.kind === 'terminal') {
    const cell = node.activityId ? processActivity.telemetryCell(node.activityId) : undefined;
    return cell?.quiet ?? null;
  }
  return null;
}

/**
 * The daemon holds this terminal working only for the background work its agent started
 * (`process:activity {phase: 'background'}`): drawn as "working" with the slow background orb, in
 * the rail as in the Inbox, so a row reads the same in both.
 */
export function inBackgroundOf(node: RailNode): boolean {
  if (node.status !== 'working' || (node.kind !== 'process' && node.kind !== 'terminal') || !node.activityId) return false;
  return processActivity.telemetryCell(node.activityId)?.phase === 'background';
}

/** The app's stores, as the graph reads them. */
export function appRailSources(): RailGraphSources {
  return {
    desktops: () => desktopStore.desktops,
    hostOf: (p) => {
      const proc = p as DesktopProcess;
      const key = processConnectionKey(proc);
      const sm = proc.sessionManagerId ? sessionManagerStore.getSessionManager(proc.sessionManagerId) : undefined;
      return { key, label: hostLabelOf(key, sm?.hostLabel ?? proc.source?.hostname ?? null) };
    },
    tasksByDesktop: () => taskStore.byDesktop,
    panelsByDesktop: () => widgetPanelStore.byDesktop,
    interruptions: () => interruptions.interruptions,
    stillLost: (sessionId, reason) => interruptions.reasonFor(sessionId) === reason,
    connectionStates: () => connectionStore.connectionStates,
    olderServer: (key) => !!connectionStore.getOlderServer(key),
    turns: () => turnIndex.allByDesktop(),
    chatSlots: () => railSources.allSlots() as Iterable<readonly [string, readonly ChatSlotLike[]]>,
    activity: () => processActivity.allStatusCells(),
    failures: () => turnIndex.allOutcomes(),
    nameOf: (id) => processActivity.nameOf(id)?.name
  };
}

let graph: RailGraph | null = null;

/**
 * The app's rail graph, created on first use (the sidebar's script) and kept for the life of the
 * page. Never created during a template read: it writes its cells as it is built.
 */
export function railGraph(): RailGraph {
  if (!graph) {
    graph = createRailGraph(appRailSources());
    connectRailGraph(graph);
  }
  return graph;
}

// --- Rows, focus, the transient slot -----------------------------------------------------------

/** A focusable row: a desktop (`desktop:<id>`), a child node (its node key), or "+n more". */
export type RailRowKey = string;

export const desktopRowKey = (desktopId: string): RailRowKey => `desktop:${desktopId}`;
export const moreRowKey = (desktopId: string): RailRowKey => `more:${desktopId}`;
/** A host note under a desktop (1d): one per desktop and host. */
export const hostNoteRowKey = (desktopId: string, connectionKey: string): RailRowKey => `host:${desktopId}:${connectionKey}`;

export interface RailToast {
  id: number;
  text: string;
  /** Close toasts offer Undo; key notices do not. */
  undo?: () => void;
  kind: 'close' | 'notice';
}

const TOAST_MS = 5000;

function createRailStore() {
  const expanded = new SvelteSet<string>();
  /** Desktops whose "+ n more" was opened. */
  const showAll = new SvelteSet<string>();
  /** Per desktop, its rows past the tenth that were shown for their state and stay (`keepLate`). */
  const late = new SvelteMap<string, ReadonlySet<string>>();
  let focusedKey = $state<RailRowKey | null>(null);
  let toast = $state<RailToast | null>(null);
  let announcement = $state('');
  let toastTimer: ReturnType<typeof setTimeout> | null = null;
  let toastSeq = 0;
  /** The last rail act that Ctrl+Z can take back. */
  let lastUndo: (() => void) | null = null;
  /** The desktop the last close named, while Undo can still reopen it. */
  let lastClosed: { id: string; undo: () => void } | null = null;
  /** Keys whose "does nothing here" notice was already given this session (§5.1). */
  const announcedKeys = new Set<string>();
  /** Where Ctrl+Shift+B returns to when it leaves the rail. Not state: nothing renders it. */
  let returnTo: HTMLElement | null = null;
  /** The filter (§5.2): its field is open, and what is typed in it. Survives a lens switch. */
  let filterOpen = $state(false);
  let filterQuery = $state('');
  /**
   * A lens asked for from outside the rail (the status bar's Fleet and Projects): the rail shows it,
   * expanded. A sequence, so asking for the lens already showing still re-reveals the rail.
   */
  let lensRequest = $state<{ id: string; seq: number } | null>(null);
  let lensRequestSeq = 0;
  // The one live region's voice (§5.3): at most one message per 2s, merged, never dropped. A
  // merged message lands from a timer, outside any Svelte event, so it is flushed there.
  const announcer = createAnnouncer(
    (text) => {
      announcement = text;
    },
    {
      setTimer: (fn, ms) =>
        setTimeout(() => {
          fn();
          flushSync();
        }, ms)
    }
  );

  function showToast(next: Omit<RailToast, 'id'>) {
    if (toastTimer) clearTimeout(toastTimer);
    const id = ++toastSeq;
    toast = { ...next, id };
    announcer.say(next.text);
    toastTimer = setTimeout(() => {
      toastTimer = null;
      if (toast?.id === id) {
        toast = null;
        flushSync();
      }
    }, TOAST_MS);
  }

  function dismissToast() {
    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = null;
    toast = null;
  }

  // Every close, whichever path closed it, names the desktop and what kept running (§4.3).
  railSources.onClosed((note) => {
    const undo = () => {
      dismissToast();
      void desktopStore.reattachDesktop(note.id);
    };
    lastUndo = undo;
    lastClosed = { id: note.id, undo };
    showToast({ kind: 'close', text: closeToastText(note.name, note.summary), undo });
    flushSync();
  });
  // Shut down since: there is nothing left to bring back.
  onDesktopEdit((edit) => {
    if (edit.kind !== 'gone' || edit.id !== lastClosed?.id) return;
    if (toast?.undo === lastClosed.undo) dismissToast();
    if (lastUndo === lastClosed.undo) lastUndo = null;
    lastClosed = null;
    flushSync();
  });

  return {
    get lensRequest() {
      return lensRequest;
    },
    /** Show a rail lens ('inbox' | 'sessions' | 'projects' | 'fleet'), expanding the rail. */
    showLens(id: string) {
      lensRequest = { id, seq: ++lensRequestSeq };
    },
    isExpanded: (desktopId: string) => expanded.has(desktopId),
    setExpanded(desktopId: string, open: boolean) {
      if (open) expanded.add(desktopId);
      else expanded.delete(desktopId);
    },
    toggleExpanded(desktopId: string) {
      if (expanded.has(desktopId)) expanded.delete(desktopId);
      else expanded.add(desktopId);
    },
    isShowingAll: (desktopId: string) => showAll.has(desktopId),
    /** Rows past the tenth that were shown for their state, and stay while the user is with them (DesktopTree). */
    keptLate: (desktopId: string): ReadonlySet<string> | undefined => late.get(desktopId),
    keepLate(desktopId: string, keys: readonly string[]) {
      const held = late.get(desktopId);
      if (keys.every((k) => held?.has(k))) return;
      late.set(desktopId, new Set([...(held ?? []), ...keys]));
    },
    letLateGo(desktopId: string) {
      late.delete(desktopId);
    },
    showAllOf(desktopId: string) {
      showAll.add(desktopId);
    },

    get focusedKey() {
      return focusedKey;
    },
    /** The row with the roving tab stop; survives lens switches and collapse. */
    setFocused(key: RailRowKey | null) {
      focusedKey = key;
    },

    get toast() {
      return toast;
    },
    dismissToast,
    get announcement() {
      return announcement;
    },
    /**
     * Say something in the rail's live region. A `topic` replaces a still-queued message of the
     * same topic (the filter's count); everything else waits its turn and is merged, never lost.
     */
    /** A visible notice (and spoken): for an act whose outcome the row itself does not show. */
    notice(text: string) {
      showToast({ kind: 'notice', text });
    },
    say(text: string, topic?: string) {
      announcer.say(text, topic);
    },

    /**
     * A familiar destructive key was consumed on a row it does not apply to. Says so once per key
     * per session, then stays silent (§5.1: a key that does nothing reads as a hang).
     */
    noteConsumedKey(keyName: string, sentence: string) {
      if (announcedKeys.has(keyName)) return;
      announcedKeys.add(keyName);
      showToast({ kind: 'notice', text: sentence });
    },

    /** Ctrl+Z on the rail: takes back the last rail act. False when there is none. */
    undoLast(): boolean {
      const undo = lastUndo;
      if (!undo) return false;
      lastUndo = null;
      undo();
      return true;
    },

    get filterOpen() {
      return filterOpen;
    },
    get filterQuery() {
      return filterQuery;
    },
    /** The field is open with something typed: the lens shows the results instead of itself. */
    get filtering() {
      return filterOpen && filterQuery.trim() !== '';
    },
    openFilter() {
      filterOpen = true;
    },
    setFilterQuery(q: string) {
      filterQuery = q;
    },
    /** Esc's second press, or a result opened: the field goes and the lens is whole again. */
    closeFilter() {
      filterOpen = false;
      filterQuery = '';
    },

    rememberReturn(el: HTMLElement | null) {
      returnTo = el;
    },
    takeReturn(): HTMLElement | null {
      const el = returnTo;
      returnTo = null;
      return el && el.isConnected ? el : null;
    },

    /** Test seam. */
    reset() {
      expanded.clear();
      showAll.clear();
      late.clear();
      focusedKey = null;
      dismissToast();
      announcer.reset();
      announcement = '';
      lastUndo = null;
      announcedKeys.clear();
      returnTo = null;
      filterOpen = false;
      filterQuery = '';
    }
  };
}

export const railStore = createRailStore();
