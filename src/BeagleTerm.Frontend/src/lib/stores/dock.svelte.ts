/**
 * Which of a desktop's started processes are DOCKED — reduced out of the main area to a card
 * on the right rail, still running.
 *
 * Docking is a display decision, not a lifetime one. This is the same split the rest of the app
 * already draws: closing a desktop detaches it while its work continues, Disconnect freezes a
 * widget panel while Close disposes it, and a client disconnect releases an agent session rather
 * than killing it. A docked process keeps its session, its output and its place in the taskbar;
 * the only thing that changes is that the desktop stops giving it room. Undocking gives it back, at
 * the END of the desktop's process list — a click on its card does it, and so does bringing it to
 * the front any other way (process-state.svelte.ts foregroundProcess). There is no "look without
 * undocking": a docked process shown in front while it stayed docked was a second view of it behind
 * the dock, and a stale one of those outlived the reconnect that replaced its session.
 * Nothing here ever stops a process — killing stays an explicit, separate act.
 *
 * Scoped per desktop, because "which processes am I not looking at right now" is a fact about
 * one workspace. A process id is only ever docked under the desktop that owns it.
 *
 * The dock is the app's ONE place for work running out of the way. There used to be a second
 * right-hand panel, "Background Tasks", beside it: a backgrounded terminal was listed there while
 * a docked one was a card here, so the same idea had two rails, two toggles and two vocabularies.
 * Backgrounding a process now docks it, and the background commands, PowerShell jobs and
 * backgrounded agent chats are sections of this rail.
 *
 * WHERE a process sits (docked or a pane) is the owning daemon's now: each dock and undock is
 * written as the process's placement (`desktop:setPlacement`), so `beaglectl desktop dock` works
 * from any host and every window agrees. Rows that carry a placement (restore, desktop.changed)
 * are applied with `applyPlacement`; a row placed before this existed carries none and leaves the
 * window's own record alone. That record (`dock.docked`) is moved to the daemon ONCE
 * (`migrateToDaemon`, guarded by `dock.migrated`) and is never deleted — a migration that fails
 * half way keeps everything it had.
 *
 * Width and collapse stay window preferences: they are how this window draws the rail.
 *
 * Persisted through `ui:pref` so a reload brings the rail back the way it was left. It is
 * deliberately NOT a desktop attachment: an attachment records that a desktop DISPLAYS
 * something, and every process here is already recorded that way. This records how it is being
 * displayed, which is exactly the kind of per-kind state `payload_json` exists to avoid
 * spreading into columns.
 */
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { sendLayoutCommand } from './layout-commands';
import { flushSync } from 'svelte';

const KEY_DOCKED = 'dock.docked';
const KEY_MIGRATED = 'dock.migrated';
const KEY_WIDTH = 'dock.width';
const KEY_COLLAPSED = 'dock.collapsed';

// Wide enough for the job and background-command cards, which used to live in a 350px panel.
export const DOCK_DEFAULT_WIDTH = 300;
export const DOCK_MIN_WIDTH = 180;
export const DOCK_MAX_WIDTH = 500;
export const DOCK_COLLAPSED_WIDTH = 40;

/**
 * A process moved between the dock and the panes. `local` is this window's own act (a click on a
 * dock card, a block's Dock); `applied` came from the daemon (restore rows, another window).
 */
export type PlacementListener = (desktopId: string, processId: string, kind: 'drawer' | 'pane',
  origin: 'local' | 'applied') => void;

function createDockStore() {
  /** desktopId -> ordered process ids. Order is the order they were docked. */
  let byDesktop = $state<Map<string, string[]>>(new Map());
  let width = $state(DOCK_DEFAULT_WIDTH);
  let collapsed = $state(false);

  /*
   * Whether the rail is on screen. It is the one place for everything running out of the way —
   * docked processes, tasks, background commands, PowerShell jobs, backgrounded agent chats — and
   * it shows itself when it has any of them, unless the user put it away. With nothing in it, it
   * shows only when asked (the status bar's toggle), to say there is nothing there.
   */
  /** How many things the rail holds right now, reported by the rail (DockSidebar). */
  let contentCount = $state(0);
  /** The user put the rail away; new work arriving brings it back (`reveal`). */
  let hidden = $state(false);
  /** The user asked to see the rail while it was empty. */
  let openedEmpty = $state(false);
  /** Which desktop `contentCount` was last reported for (plain: only compared, never rendered). */
  let countScope: string | undefined;
  /**
   * How many PROCESSES are docked on the active desktop. While there are any the rail never leaves
   * the window entirely: put away, it is a strip of their rings (the collapsed rail).
   */
  let dockedCount = $state(0);
  const placementListeners = new Set<PlacementListener>();
  /**
   * desktopId -> the process most recently docked there: the card Shift+Alt+Up selects
   * (dock-nav.ts entrySelection). Plain: only read when the key is pressed, never rendered.
   */
  const lastDocked = new Map<string, string>();
  /**
   * The keyboard was sent into the dock (Shift+Alt+Up): DockSidebar focuses this card. `seq`
   * makes a second press on the same card a new request.
   */
  let focusRequest = $state<{ desktopId: string; processId: string; seq: number } | null>(null);
  let focusSeq = 0;
  /** Where the keyboard was before it went into the dock, for Esc (like the rail's railStore). */
  let returnTo: HTMLElement | null = null;

  function notifyPlacement(desktopId: string, processId: string, kind: 'drawer' | 'pane', origin: 'local' | 'applied') {
    for (const listener of placementListeners) {
      try { listener(desktopId, processId, kind, origin); } catch (e) { console.warn('[dock] placement listener failed', e); }
    }
  }

  /** Aborts the in-flight pref reads on cleanup, so a late reply cannot land in a reset store. */
  let lifetime: AbortController | null = null;
  /** Suppress persistence until the stored values have arrived, so we never write defaults over them. */
  let loaded = false;

  function persistDocked(): void {
    if (!loaded) return;
    send('ui:pref:set', {
      key: KEY_DOCKED,
      value: JSON.stringify(Object.fromEntries(byDesktop))
    });
  }

  function setDocked(next: Map<string, string[]>): void {
    flushSync(() => {
      byDesktop = next;
    });
    persistDocked();
  }

  /** Process ids docked on a desktop, in dock order. */
  function dockedFor(desktopId: string | null | undefined): string[] {
    if (!desktopId) return [];
    return byDesktop.get(desktopId) ?? [];
  }

  function isDocked(desktopId: string, processId: string): boolean {
    return dockedFor(desktopId).includes(processId);
  }

  function dock(desktopId: string, processId: string): void {
    if (!desktopId || !processId) return;
    // Docking something is asking to see it on the rail, even after the rail was put away.
    reveal();
    const current = dockedFor(desktopId);
    if (current.includes(processId)) return;
    setDocked(new Map(byDesktop).set(desktopId, [...current, processId]));
    lastDocked.set(desktopId, processId);
    sendLayoutCommand('desktop:setPlacement', { processId, placement: 'drawer' });
    notifyPlacement(desktopId, processId, 'drawer', 'local');
  }

  /**
   * A placement the daemon holds (from a restore row or desktop.changed), applied without being
   * sent back. `kind` null/undefined means "never placed": nothing to apply.
   */
  function applyPlacement(desktopId: string, processId: string, kind: string | null | undefined): void {
    if (!desktopId || !processId || (kind !== 'drawer' && kind !== 'pane')) return;
    const current = dockedFor(desktopId);
    const docked = current.includes(processId);
    if ((kind === 'drawer') === docked) return;
    const next = new Map(byDesktop);
    // A process docked under another desktop moved: it is only ever docked where it lives.
    for (const [d, ids] of next) {
      if (d !== desktopId && ids.includes(processId)) {
        const rest = ids.filter((id) => id !== processId);
        if (rest.length > 0) next.set(d, rest);
        else next.delete(d);
      }
    }
    if (kind === 'drawer') {
      next.set(desktopId, [...current, processId]);
      lastDocked.set(desktopId, processId);
      hidden = false;
    } else {
      const remaining = current.filter((id) => id !== processId);
      if (remaining.length > 0) next.set(desktopId, remaining);
      else next.delete(desktopId);
    }
    setDocked(next);
    notifyPlacement(desktopId, processId, kind, 'applied');
  }

  /**
   * Moves the window's own dock record to the daemons, once. Each docked process becomes a
   * `drawer` placement on the desktop that owns it; `dock.migrated` is set only when every write
   * was accepted, so a partial failure is retried on the next start. `dock.docked` is kept.
   */
  async function migrateToDaemon(signal: AbortSignal): Promise<void> {
    const migrated = await tryRequest<{ key: string; value: string | null }>(
      'ui:pref:get', { key: KEY_MIGRATED },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    if (signal.aborted || !migrated.ok || migrated.value.value === '1') return;
    const writes: Promise<boolean>[] = [];
    for (const ids of byDesktop.values()) {
      for (const processId of ids) {
        writes.push(
          tryRequest('desktop:setPlacement', { processId, placement: 'drawer' }, { signal })
            .then((o) => o.ok)
        );
      }
    }
    const results = await Promise.all(writes);
    if (signal.aborted) return;
    if (results.every(Boolean)) send('ui:pref:set', { key: KEY_MIGRATED, value: '1' });
    else console.warn('[dock] some docked processes could not be moved to their desktops; will retry next start');
  }

  /** The rail is on screen: shown, or put away while processes are docked (then as a strip). */
  function isVisible(): boolean {
    return (!hidden && (contentCount > 0 || openedEmpty)) || dockedCount > 0;
  }

  /** Put away with processes docked: drawn as the strip of their rings, not hidden. */
  function isStrip(): boolean {
    return hidden && dockedCount > 0;
  }

  /**
   * Called from the rail's own effect, which is already inside a flush — so no flushSync here.
   * More than before means new work arrived (a task, a job, a docked process): it brings a
   * put-away rail back, whichever path added it. Less never does.
   */
  function setContentCount(next: number, scope?: string, docked = 0): void {
    dockedCount = docked;
    // The count is the ACTIVE desktop's: switching to a fuller desktop raises it without
    // anything new arriving, and must not undo the user putting the rail away.
    const sameScope = scope === countScope;
    countScope = scope;
    if (next === contentCount) return;
    if (next > contentCount && sameScope) hidden = false;
    contentCount = next;
  }

  /** New work arrived: take the rail out of hiding. Collapse is left as the user set it. */
  function reveal(): void {
    if (!hidden) return;
    hidden = false;
    flushSync();
  }

  /** Show the rail at full width — an explicit ask, such as the notification bell. */
  function open(): void {
    hidden = false;
    openedEmpty = true;
    flushSync();
    if (collapsed) setCollapsed(false);
  }

  /** The status bar's toggle: put the rail away if it is showing, otherwise open it. */
  function toggleVisible(): void {
    if (isVisible() && !isStrip()) {
      hidden = true;
      openedEmpty = false;
      flushSync();
    } else {
      open();
    }
  }

  /**
   * Out of the drawer. It drops in at the END of its desktop's process list (the daemon's
   * SetPlacement moves its row there; desktop.svelte.ts onPlacement mirrors it) and adds no pane:
   * whoever undocked it decides where it shows — a click on its card brings it to the front, a
   * tmux split lays it out beside its own new pane (tmux-panes.ts).
   */
  function undock(desktopId: string, processId: string): void {
    const current = dockedFor(desktopId);
    if (!current.includes(processId)) return;
    const remaining = current.filter((id) => id !== processId);
    const next = new Map(byDesktop);
    if (remaining.length > 0) next.set(desktopId, remaining);
    else next.delete(desktopId);
    setDocked(next);
    sendLayoutCommand('desktop:setPlacement', { processId, placement: 'pane' });
    notifyPlacement(desktopId, processId, 'pane', 'local');
  }

  /**
   * The user's own order for a desktop's docked processes (drag-to-sort, Alt+arrows). Only ids
   * already docked there are taken, in the order given; any docked id the caller left out keeps
   * its place after them, so a reorder racing a dock never drops a card. Placement (drawer/pane) is
   * the daemon's and is unchanged; the order is this window's preference, kept with the dock record.
   */
  function reorder(desktopId: string, order: readonly string[]): void {
    const current = dockedFor(desktopId);
    const named = order.filter((id, i) => current.includes(id) && order.indexOf(id) === i);
    const next = [...named, ...current.filter((id) => !named.includes(id))];
    if (next.join('\u001f') === current.join('\u001f')) return;
    setDocked(new Map(byDesktop).set(desktopId, next));
  }

  /**
   * Shift+Alt+Up: put the keyboard on `processId`'s card in this desktop's dock, bringing the rail
   * out (expanded) if it was put away or collapsed. False when it is not docked there — the caller
   * says so instead.
   */
  function requestFocus(desktopId: string, processId: string | null): boolean {
    if (!desktopId || !processId || !isDocked(desktopId, processId)) return false;
    if (hidden || collapsed || !isVisible()) open();
    focusRequest = { desktopId, processId, seq: ++focusSeq };
    flushSync();
    return true;
  }

  /** The most recently docked process on a desktop, if any (see `lastDocked`). */
  function lastDockedFor(desktopId: string | null | undefined): string | null {
    return desktopId ? (lastDocked.get(desktopId) ?? null) : null;
  }

  /** Remember where the keyboard was before going into the dock; null forgets. */
  function rememberReturn(el: HTMLElement | null): void {
    returnTo = el;
  }

  /** Where Esc goes back to (once). */
  function takeReturn(): HTMLElement | null {
    const el = returnTo;
    returnTo = null;
    return el;
  }

  function toggle(desktopId: string, processId: string): void {
    if (isDocked(desktopId, processId)) undock(desktopId, processId);
    else dock(desktopId, processId);
  }

  /**
   * Drop entries for processes that no longer exist. Called with the desktop's live process
   * ids, so an exited-and-reaped process cannot leave a card behind pointing at nothing.
   * A process that is merely detached or exited still EXISTS and keeps its card — the rail is
   * where you go to notice that, and silently removing it would hide the outcome.
   */
  function reconcile(desktopId: string, liveProcessIds: readonly string[]): void {
    const current = dockedFor(desktopId);
    if (current.length === 0) return;
    const live = new Set(liveProcessIds);
    const kept = current.filter((id) => live.has(id));
    if (kept.length === current.length) return;
    const next = new Map(byDesktop);
    if (kept.length > 0) next.set(desktopId, kept);
    else next.delete(desktopId);
    setDocked(next);
  }

  /** Forget a whole desktop's rail — used when the desktop itself is gone. */
  function forgetDesktop(desktopId: string): void {
    lastDocked.delete(desktopId);
    if (!byDesktop.has(desktopId)) return;
    const next = new Map(byDesktop);
    next.delete(desktopId);
    setDocked(next);
  }

  function setWidth(next: number): void {
    const clamped = Math.min(DOCK_MAX_WIDTH, Math.max(DOCK_MIN_WIDTH, Math.round(next)));
    flushSync(() => {
      width = clamped;
    });
    if (loaded) send('ui:pref:set', { key: KEY_WIDTH, value: String(clamped) });
  }

  function resetWidth(): void {
    setWidth(DOCK_DEFAULT_WIDTH);
  }

  function setCollapsed(next: boolean): void {
    flushSync(() => {
      collapsed = next;
    });
    if (loaded) send('ui:pref:set', { key: KEY_COLLAPSED, value: String(next) });
  }

  function toggleCollapsed(): void {
    // The strip expands into the rail, whatever the stored collapse said.
    if (isStrip()) {
      open();
      return;
    }
    setCollapsed(!collapsed);
  }

  /** Applies one stored value. Absent, corrupt or out-of-range values leave the default. */
  function applyStored(key: string, value: string | null): void {
    if (value == null) return;
    if (key === KEY_DOCKED) {
      try {
        const parsed: unknown = JSON.parse(value);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const next = new Map<string, string[]>();
          for (const [desktopId, ids] of Object.entries(parsed as Record<string, unknown>)) {
            if (Array.isArray(ids)) {
              const clean = ids.filter((id): id is string => typeof id === 'string');
              if (clean.length > 0) next.set(desktopId, clean);
            }
          }
          flushSync(() => {
            byDesktop = next;
          });
        }
      } catch {
        // A corrupt entry reads as "nothing docked", never as a crash on startup.
      }
    } else if (key === KEY_WIDTH) {
      const w = parseInt(value, 10);
      if (Number.isFinite(w) && w >= DOCK_MIN_WIDTH && w <= DOCK_MAX_WIDTH) {
        flushSync(() => {
          width = w;
        });
      }
    } else if (key === KEY_COLLAPSED) {
      flushSync(() => {
        collapsed = value === 'true';
      });
    }
  }

  function initialize(): void {
    cleanup();
    const controller = new AbortController();
    lifetime = controller;

    // Only flip `loaded` once every key has SETTLED. Persisting after the first reply would write
    // this store's defaults over the keys whose values are still in flight — the same trap the
    // sidebar's width/collapsed pair documents. Settled, not replied: a key whose reply is lost or
    // fails keeps its default once rpc.ts's silence deadline ends it. Gating on replies alone
    // meant one dropped `ui:pref:value` left `loaded` false, and the rail was never saved again.
    const keys = [KEY_DOCKED, KEY_WIDTH, KEY_COLLAPSED];
    let settled = 0;
    for (const key of keys) {
      void tryRequest<{ key: string; value: string | null }>(
        'ui:pref:get', { key },
        { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal: controller.signal }
      ).then((outcome) => {
        if (controller.signal.aborted) return;
        if (outcome.ok) applyStored(key, outcome.value.value ?? null);
        else console.warn(`[dock] could not load ${key}, using the default: ${outcome.error.message}`);
        settled += 1;
        if (settled >= keys.length) {
          loaded = true;
          void migrateToDaemon(controller.signal);
        }
      });
    }
  }

  function cleanup(): void {
    lifetime?.abort();
    lifetime = null;
    loaded = false;
    byDesktop = new Map();
    width = DOCK_DEFAULT_WIDTH;
    collapsed = false;
    contentCount = 0;
    dockedCount = 0;
    countScope = undefined;
    hidden = false;
    openedEmpty = false;
    lastDocked.clear();
    focusRequest = null;
    returnTo = null;
  }

  return {
    get width() {
      return width;
    },
    /** Drawn collapsed: by choice, or as the strip a put-away rail with docked processes becomes. */
    get collapsed() {
      return collapsed || isStrip();
    },
    get visible() {
      return isVisible();
    },
    get contentCount() {
      return contentCount;
    },
    setContentCount,
    /** Listen for processes moving between the dock and the panes; returns the unsubscribe. */
    onPlacement(listener: PlacementListener): () => void {
      placementListeners.add(listener);
      return () => placementListeners.delete(listener);
    },
    /** The pending "keyboard into the dock" request (DockSidebar acts on it). */
    get focusRequest() {
      return focusRequest;
    },
    requestFocus,
    lastDockedFor,
    rememberReturn,
    takeReturn,
    reveal,
    open,
    toggleVisible,
    dockedFor,
    isDocked,
    dock,
    undock,
    reorder,
    toggle,
    applyPlacement,
    reconcile,
    forgetDesktop,
    setWidth,
    resetWidth,
    setCollapsed,
    toggleCollapsed,
    initialize,
    cleanup
  };
}

export const dockStore = createDockStore();
