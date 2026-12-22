/**
 * Live desktops: applies what OTHER clients did to the desktops the daemons own.
 *
 * A desktop belongs to its host's daemon, and the daemon now announces every write to it as
 * `desktop.changed` — a revision, the op, who made it, and the full resulting rows. The backend
 * relays each one here as `desktop:changed` with the host it came from. So a `bctl desktop new
 * fleet` typed on an SSH host puts a tab in this window, a `desktop dock` from a script moves the
 * card, and a second window sees this one's edits.
 *
 * Four rules, each the reason a piece of this exists:
 *
 * - **Never apply your own edit twice.** Every edit this window makes is already on screen
 *   (optimistic), and carries an `originRequestId` the daemon echoes (layout-commands.ts). An echo
 *   is recognised and skipped — by that id, or, for a write sent without one, by `self` (made
 *   through this backend) with no id at all. A forwarded edit (a CLI's, performed by this backend)
 *   carries an id of its own, so it is applied.
 * - **Your own edit wins over anything older.** Every change carries full rows, so one made just before this window's
 *   edit still holds the old value and arrives after it. What this window edited is taken only from newer rows
 *   (own-edits.ts), by revision.
 * - **A gap means re-list, never guess.** Revisions are per daemon (`daemonInstanceId`) and
 *   consecutive. A skipped revision (a slow window's queue overflowed) or a restarted daemon is
 *   answered by asking that host for its desktops again (`desktop:list`) and reconciling.
 * - **Do not take the window over.** A desktop another client made opens as a tab without being
 *   activated. A focus request (`bctl desktop focus`) switches tab only when the window already
 *   has focus; otherwise the tab is lit (attention), so a script never steals the keyboard.
 *
 * Kept out of desktop.svelte.ts (god-objects rule): it talks to the desktop store only through
 * `desktopStore.remote`, which applies a change without sending it back.
 */

import { flushSync } from 'svelte';
import { on } from './messages';
import { tryRequest } from './rpc';
import { isOwnEdit } from './layout-commands';
import { ownLayoutEdits, type RowsAt } from './own-edits';
import { desktopStore } from './desktop.svelte';
import { paneTabs } from './pane-tabs.svelte';
import type { PaneTabsState } from './pane-tabs.svelte';
import { dockStore } from './dock.svelte';
import { attentionStore } from './attention.svelte';
import { centerFocus } from './center-focus.svelte';
import { applyWindowCommand } from './window-commands';
import { sessionManagerStore } from './session-manager.svelte';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { unplacedStore } from './unplaced.svelte';
import { hostDesktopsStore } from './host-desktops.svelte';
import { isGone, noteDesktopEdit } from './desktop-edits';
import type { Desktop, DesktopProcess } from '$lib/types/desktop';

interface Row {
  id: string;
  name: string;
  detachedAt?: string | null;
  processes?: Array<{
    id: string; type?: string | null; name?: string | null; command?: string | null; sessionKey?: string | null;
    placement?: { kind?: string; column?: string | null } | null;
  }>;
  /** The desktop's dock columns (dock-columns.ts); absent from a daemon that predates them. */
  dockColumns?: unknown;
  /** Its attachments: in a listing, never in a change's rows. */
  attachments?: Array<{ kind: string; payload?: unknown }> | null;
  /** The desktop's home machine (utils/desktop-home.ts); absent from a daemon that predates it. */
  homeHostKey?: string | null;
}

export interface DesktopChanged {
  host?: string | null;
  daemonInstanceId?: string;
  rev?: number;
  op?: string;
  origin?: { clientId?: string | null; requestId?: string | null };
  self?: boolean;
  desktopId?: string;
  processId?: string;
  fromDesktopId?: string;
  desktops?: Row[];
  removed?: string[];
  /** Op `paneTabs`: the desktop's pane tab groups as its owner holds them now. */
  paneTabs?: PaneTabsState;
}

/**
 * What the GUI backend resolved a request's references to (DaemonDesktopBackend.RelayResolvedAsync,
 * the one rule — BeagleTerm.Layout.DesktopReference — over every host the window reaches). The page
 * never resolves a typed reference itself: it used to, over its own tabs only, with a third copy of
 * the rule.
 */
interface Resolved {
  /** The one desktop `desktop` names; absent when it names none or several. */
  desktopId?: string;
  /** The one process `process` names, and the desktop it is on. */
  processId?: string;
  processDesktopId?: string;
  /** Which references matched more than one. */
  ambiguous?: ('desktop' | 'process')[];
}

export interface FocusRequested extends Resolved {
  host?: string | null;
  desktop?: string;
  process?: string;
}

export interface SplitRequested extends Resolved {
  host?: string | null;
  process?: string;
  beside?: string;
  desktop?: string;
  dir?: string;
  off?: boolean;
}

/**
 * `bctl term create --readonly --desktop D` (docs/features/readonly-terminals.md): a terminal the
 * daemon just made, no desktop shows yet, to be shown on `desktop`. The process facts come with it, as the
 * dock's Unplaced entry carries them, because no desktop row names the process yet.
 */
export interface PlaceRequested extends Resolved {
  host?: string | null;
  /** The daemon's process id. */
  process?: string;
  desktop?: string;
  sessionManagerId?: string;
  command?: string;
  args?: string[];
  title?: string | null;
  /** A read-only terminal (process.createReadonly); a UI action's result terminal is not one. */
  readonly?: boolean;
  /**
   * Show it in front: the user just asked for it (a UI action's result terminal, docs/features/ui-actions.md). It
   * becomes its desktop's focused tile, and that desktop the one in front while the window has focus.
   */
  focus?: boolean;
}

/** What desktop-sync needs from the rest of the app — the stores by default, fakes in tests. */
export interface DesktopSyncDeps {
  desktops(): readonly Desktop[];
  /** Closed here, with the host each is known to be on. */
  detached?(): readonly { id: string; host?: string | null }[];
  activeDesktopId(): string | null;
  windowHasFocus(): boolean;
  remote: typeof desktopStore.remote;
  applyPlacement(desktopId: string, processId: string, kind: string | null | undefined, column?: string | null): boolean;
  /** The desktop's dock columns as a row carries them (a row without them changes nothing). */
  applyDockColumns(desktopId: string, columns: unknown): void;
  light(desktopId: string, reason: string, desktopName: string): void;
  list(host: string | null): Promise<Row[] | null>;
  /** The host's listing on the rail follows every write, this window's own included. */
  listing?: { applyChange(c: DesktopChanged): void; relistHost(host: string | null): void };
  split(req: SplitRequested): string | undefined;
  /** The desktop's pane tabs: what the owner announced, or what a listing holds. */
  paneTabs?: Pick<typeof paneTabs, 'announced' | 'restore'>;
  /** Shows a terminal no desktop shows on `desktopId`; a reason when it could not. */
  place(desktopId: string, req: PlaceRequested): string | undefined;
  /** The tile showing a daemon process, once placed: what a `focus` placement brings forward. */
  locate?(daemonProcessId: string): { desktopId: string; processId: string } | undefined;
}

const hostKey = (host: string | null | undefined) => host ?? '';

export function createDesktopSync(deps: DesktopSyncDeps) {
  /** Last revision seen per host, under the daemon instance that minted it. */
  const seen = new Map<string, { instance: string; rev: number }>();
  /** Hosts with a re-list in flight; a second gap waits for it rather than racing it. */
  const relisting = new Map<string, Promise<void>>();

  /** The change being applied, if one is: a desktop it creates is not a tab until it settles. */
  let applying: Promise<void> | null = null;

  /** Which host each desktop was last heard of on: what a fresh listing of that host can prove gone. */
  const heardOn = new Map<string, string>();

  /** The desktops known to be on a host now. Read before asking it: one made while it answers is not missing. */
  function knownOn(host: string | null): Set<string> {
    const key = hostKey(host);
    return new Set([
      ...[...heardOn].filter(([, h]) => h === key).map(([id]) => id),
      ...(deps.detached?.() ?? []).filter((d) => d.host !== undefined && hostKey(d.host) === key).map((d) => d.id)
    ]);
  }

  /** A host's full listing no longer has these: shut down while this window was not told. */
  function dropVanished(host: string | null, known: ReadonlySet<string>, rows: readonly Row[]) {
    const here = new Set(rows.map((r) => r.id));
    for (const id of known) {
      if (here.has(id)) continue;
      heardOn.delete(id);
      noteDesktopEdit({ kind: 'gone', id });
      deps.remote.dropTab(id, null);
    }
    for (const id of here) heardOn.set(id, hostKey(host));
  }

  const isTab = (id: string) => deps.desktops().some((d) => d.id === id);

  /** What rows asked for now are at least as new as. */
  const heardUpTo = (host: string | null): RowsAt => seen.get(hostKey(host)) ?? { instance: '', rev: -1 };

  function applyPlacements(rows: readonly Row[], at: RowsAt) {
    for (const row of rows) {
      // Columns first: a placement names one of them.
      if (ownLayoutEdits.mayApply(`columns:${row.id}`, at)) deps.applyDockColumns(row.id, row.dockColumns);
      const undocked = (row.processes ?? [])
        .filter((p) => ownLayoutEdits.mayApply(`process:${p.id}`, at))
        .filter((p) => deps.applyPlacement(row.id, p.id, p.placement?.kind, p.placement?.column ?? null));
      deps.remote.settlePlacements(row.id, undocked.map((p) => p.id));
    }
  }

  /** Opens desktops that are attached on the daemon and are not tabs here, without activating. */
  async function openNew(host: string | null, ids: string[]) {
    if (ids.length === 0) return;
    // The change carries rows without attachments; the listing is the full record restore needs.
    const at = heardUpTo(host);
    const rows = await deps.list(host);
    if (!rows) return;
    for (const id of ids) {
      if (isTab(id) || isGone(id) || !ownLayoutEdits.mayApply(`tab:${id}`, at)) continue;
      const row = rows.find((r) => r.id === id);
      if (!row || row.detachedAt) continue;
      deps.remote.open(id, rows);
      if (isTab(id)) deps.light(id, 'Opened from another terminal', row.name);
    }
  }

  /** Reconciles one host's desktops with a fresh listing: the answer to a gap or a new daemon. */
  function relist(host: string | null): Promise<void> {
    const key = hostKey(host);
    const inFlight = relisting.get(key);
    if (inFlight) return inFlight;
    deps.listing?.relistHost(host);
    const run = (async () => {
      const known = knownOn(host);
      const at = heardUpTo(host);
      // Asked before a shutdown, it can answer after it: what is gone is not opened again.
      const rows = (await deps.list(host))?.filter((r) => !isGone(r.id));
      if (!rows) return;
      dropVanished(host, known, rows);
      const open: string[] = [];
      for (const row of rows) {
        if (row.detachedAt) {
          if (isTab(row.id)) deps.remote.dropTab(row.id, detachedEntry(row));
        } else if (isTab(row.id)) {
          if (ownLayoutEdits.mayApply(`name:${row.id}`, at)) deps.remote.rename(row.id, row.name);
        } else if (ownLayoutEdits.mayApply(`tab:${row.id}`, at)) {
          open.push(row.id);
        }
      }
      applyPlacements(rows, at);
      for (const row of rows) if (isTab(row.id) && row.attachments) deps.paneTabs?.restore(row.id, row.attachments);
      for (const id of open) {
        if (!isTab(id)) deps.remote.open(id, rows);
      }
    })().finally(() => relisting.delete(key));
    relisting.set(key, run);
    return run;
  }

  function detachedEntry(row: Row) {
    return { name: row.name, detachedAt: row.detachedAt ?? new Date().toISOString(), processCount: row.processes?.length ?? 0 };
  }

  /**
   * True when this change follows the last one seen from its daemon. A change from a daemon not
   * seen before is a baseline, not a gap: what happened before it was in the restore.
   */
  function inSequence(c: DesktopChanged): boolean {
    const key = hostKey(c.host);
    const prev = seen.get(key);
    const instance = c.daemonInstanceId ?? '';
    const rev = typeof c.rev === 'number' ? c.rev : NaN;
    if (!Number.isFinite(rev)) return false;
    seen.set(key, { instance, rev: prev && prev.instance === instance ? Math.max(prev.rev, rev) : rev });
    if (!prev) return true;
    if (prev.instance !== instance) return false;
    if (rev <= prev.rev) return true; // a duplicate or late echo: nothing new, nothing lost
    return rev === prev.rev + 1;
  }

  function isOwn(c: DesktopChanged): boolean {
    const requestId = c.origin?.requestId;
    if (isOwnEdit(requestId)) return true;
    return c.self === true && !requestId;
  }

  function onChanged(c: DesktopChanged): Promise<void> {
    const run = applyChange(c);
    const tracked = run.finally(() => { if (applying === tracked) applying = null; });
    applying = tracked;
    return tracked;
  }

  async function applyChange(c: DesktopChanged): Promise<void> {
    const host = c.host ?? null;
    const at: RowsAt = { instance: c.daemonInstanceId ?? '', rev: c.rev ?? -1 };
    if (c.origin?.requestId) ownLayoutEdits.echoed(c.origin.requestId, at);
    deps.listing?.applyChange(c);
    for (const r of c.desktops ?? []) heardOn.set(r.id, hostKey(host));
    for (const id of c.removed ?? []) heardOn.delete(id);
    if (!inSequence(c)) {
      await relist(host);
      return;
    }
    // The home machine is the daemon's decision even for this window's own write: its first terminal's add sets it,
    // and the window only learns it from the row. Idempotent, so applied before the own-echo skip.
    for (const r of c.desktops ?? []) {
      if (typeof r.homeHostKey === 'string' && r.homeHostKey && isTab(r.id)) deps.remote.setHomeHost?.(r.id, r.homeHostKey);
    }
    // Pane tabs carry their own order (seq), and this window's own change is in what is announced.
    if (c.op === 'paneTabs') {
      if (c.desktopId && c.paneTabs) deps.paneTabs?.announced(c.desktopId, c.paneTabs);
      return;
    }
    if (isOwn(c)) return;
    const rows = c.desktops ?? [];
    switch (c.op) {
      case 'create':
      case 'reattach':
        await openNew(host, rows.filter((r) => !r.detachedAt).map((r) => r.id));
        break;
      case 'rename':
        for (const r of rows) if (isTab(r.id) && ownLayoutEdits.mayApply(`name:${r.id}`, at)) deps.remote.rename(r.id, r.name);
        break;
      case 'detach': {
        const replacements: string[] = [];
        for (const r of rows) {
          if (r.detachedAt) deps.remote.dropTab(r.id, detachedEntry(r));
          else if (!isTab(r.id)) replacements.push(r.id);
        }
        await openNew(host, replacements);
        break;
      }
      case 'shutdown':
        for (const id of c.removed ?? []) {
          noteDesktopEdit({ kind: 'gone', id });
          deps.remote.dropTab(id, null);
        }
        break;
      // A panel peeled out of (or put back into) its pane's tabs elsewhere: part of how the tabs are grouped.
      case 'addProcess':
        for (const r of rows) for (const p of r.processes ?? []) if (p.type === 'panel') deps.remote.addPanel?.(r.id, p);
        break;
      case 'removeProcess':
        if (c.processId) deps.remote.removePanel?.(c.processId);
        break;
      case 'moveProcess':
        // Both desktops are tabs here: the same process, shown on the other tab. Otherwise the
        // tab that lost or gained it is reconciled from its host's listing.
        if (c.processId && !ownLayoutEdits.mayApply(`process:${c.processId}`, at)) break;
        if (!(c.processId && c.desktopId && deps.remote.relocateProcess(c.processId, c.desktopId))) {
          await relist(host);
        }
        break;
    }
    applyPlacements(rows, at);
    flushSync();
  }

  function onFocusRequested(r: FocusRequested): void {
    let desktopId: string | undefined;
    let processId: string | undefined;
    if (r.process) {
      desktopId = r.processDesktopId;
      processId = r.processId;
    } else if (r.desktop) {
      desktopId = r.desktopId;
      if (!desktopId && r.processId) {
        // The reference names a process after all (the CLI could not tell on its own host).
        desktopId = r.processDesktopId;
        processId = r.processId;
      }
    }
    if (!desktopId || !deps.desktops().some((d) => d.id === desktopId)) {
      console.warn(
        `[desktop:focusRequested] ${r.ambiguous?.length ? 'more than one match for' : 'nothing here matches'}`,
        r.desktop ?? r.process
      );
      return;
    }
    if (deps.windowHasFocus()) {
      deps.remote.focus(desktopId, processId);
    } else {
      const name = deps.desktops().find((d) => d.id === desktopId)?.name ?? '';
      deps.light(desktopId, 'Asked for from another terminal', name);
    }
    flushSync();
  }

  function onSplitRequested(r: SplitRequested): void {
    // A desktop the reference did not resolve to exactly one must not become "the active one".
    const why = r.desktop && !r.desktopId
      ? `${r.ambiguous?.includes('desktop') ? 'more than one desktop matches' : 'no desktop matches'} ${r.desktop}`
      : deps.split(r);
    if (why) console.warn('[desktop:splitRequested]', why);
    flushSync();
  }

  function onPlaceRequested(r: PlaceRequested, waited = false): void {
    // Already shown somewhere (the backend resolved the process to a tab's row): nothing to place.
    if (r.processId) return;
    // A desktop the daemon made for this terminal arrives as a change just before it; still being opened, it is waited
    // for once, rather than the terminal being dropped as "not open in this window".
    if (!waited && applying && r.desktopId && !deps.desktops().some((d) => d.id === r.desktopId)) {
      const again = () => onPlaceRequested(r, true);
      void applying.then(again, again);
      return;
    }
    const why = !r.process
      ? 'no terminal named'
      : !r.desktopId
        ? `${r.ambiguous?.includes('desktop') ? 'more than one desktop matches' : 'no desktop matches'} ${r.desktop ?? ''}`
        : !deps.desktops().some((d) => d.id === r.desktopId)
          ? `desktop ${r.desktop ?? r.desktopId} is not open in this window`
          : deps.place(r.desktopId, r);
    if (why) console.warn('[desktop:placeRequested]', why);
    else if (r.focus) bringForward(r);
    flushSync();
  }

  /** A placed terminal the user asked for: in front of its desktop, and its desktop in front while the window has focus. */
  function bringForward(r: PlaceRequested): void {
    const at = r.process ? deps.locate?.(r.process) : undefined;
    if (!at) return;
    if (deps.windowHasFocus()) {
      deps.remote.focus(at.desktopId, at.processId);
    } else {
      deps.light(at.desktopId, 'Opened for you', deps.desktops().find((d) => d.id === at.desktopId)?.name ?? '');
    }
  }

  function onSubscribed(s: { host?: string | null; daemonInstanceId?: string | null; rev?: number }): void {
    const key = hostKey(s.host);
    const prev = seen.get(key);
    const instance = s.daemonInstanceId ?? '';
    const rev = typeof s.rev === 'number' ? s.rev : 0;
    seen.set(key, { instance, rev });
    // A (re)subscription after changes this window may not have seen: re-list that host. The very
    // first one needs nothing — the restore already rendered what the daemon held.
    if (prev && (prev.instance !== instance || prev.rev !== rev)) void relist(s.host ?? null);
  }

  /** Asks every host heard from again: an edit that rows were held back for never came. */
  function relistAll(): void {
    for (const key of [...seen.keys()]) void relist(key || null);
  }

  return { onChanged, onFocusRequested, onSplitRequested, onPlaceRequested, onSubscribed, relist, relistAll };
}

/** Wires desktop-sync to the bus and the real stores. Returns the unsubscribe. */
export function startDesktopSync(): () => void {
  const sync = createDesktopSync({
    desktops: () => desktopStore.desktops,
    detached: () => desktopStore.detachedDesktops,
    activeDesktopId: () => desktopStore.activeDesktopId,
    windowHasFocus: () => typeof document !== 'undefined' && document.hasFocus(),
    remote: {
      ...desktopStore.remote,
      // `bctl desktop focus` / "show me": the one remote act that may move the keyboard
      // (docs/features/focus.md §c), and only while the window already has focus (above).
      focus: (desktopId: string, processId?: string) => {
        desktopStore.remote.focus(desktopId, processId);
        centerFocus.request(desktopId);
      }
    },
    applyPlacement: (d, p, k, c) => dockStore.applyPlacement(d, p, k, c),
    applyDockColumns: (d, c) => dockStore.applyDockColumns(d, c),
    light: (desktopId, reason, desktopName) =>
      attentionStore.request(desktopId, 'desktop-sync', reason, { durable: false, desktopName }),
    list: async (host) => {
      const outcome = await tryRequest<{ status?: string; desktops?: Row[] }>('desktop:list', { host }, {
        resultTypes: ['desktop:listed']
      });
      return outcome.ok && outcome.value.status === 'ok' ? outcome.value.desktops ?? [] : null;
    },
    listing: hostDesktopsStore,
    paneTabs,
    split: (r) =>
      applyWindowCommand(
        { cmd: 'split', process: r.processId ?? r.process, desktop: r.desktop ? r.desktopId : undefined, off: r.off },
        {
          desktops: () => desktopStore.desktops,
          activeDesktopId: () => desktopStore.activeDesktopId,
          renameProcess: desktopStore.renameProcess,
          splitWith: desktopStore.splitWith,
          closeSplit: desktopStore.closeSplit,
          openReport: () => {}
        }
      ),
    place: (desktopId, r) => {
      // On its own host, the way the dock's "Show here" puts it (DockSidebar.showHere): a terminal on another
      // host needs the window's own session manager for it, or a request would reach this computer's daemon.
      const sm = r.sessionManagerId ? sessionManagerStore.getSessionManager(r.sessionManagerId) : undefined;
      if (r.host && !sm) return `not connected to the session that holds ${r.process}`;
      const source = sm?.connectionKind && sm.connectionKind !== 'local' && sm.connectionUri
        ? ({ kind: sm.connectionKind, uri: sm.connectionUri } as DesktopProcess['source'])
        : undefined;
      const shown = desktopStore.adoptTerminal(desktopId, {
        processId: r.process!, sessionManagerId: r.sessionManagerId, command: r.command,
        args: r.args ?? [], title: r.title ?? null, ...(r.readonly ? { readonly: true } : {})
      }, source);
      if (!shown) return `could not show ${r.process}`;
      if (r.readonly) readonlyTerminals.note(r.process!);
      unplacedStore.forget(r.process!);
      return undefined;
    },
    locate: (daemonProcessId) => desktopStore.locateDaemonProcessPane(daemonProcessId)
  });
  const unsubs = [
    ownLayoutEdits.whenHeldBack(() => sync.relistAll()),
    // Nothing is heard any more, so nothing would ever be confirmed.
    () => ownLayoutEdits.reset(),
    on<DesktopChanged>('desktop:changed', (c) => void sync.onChanged(c)),
    on<FocusRequested>('desktop:focusRequested', (r) => sync.onFocusRequested(r)),
    on<SplitRequested>('desktop:splitRequested', (r) => sync.onSplitRequested(r)),
    on<PlaceRequested>('desktop:placeRequested', (r) => sync.onPlaceRequested(r)),
    on<{ host?: string | null; daemonInstanceId?: string | null; rev?: number }>('desktop:subscribed', (s) => sync.onSubscribed(s))
  ];
  return () => unsubs.forEach((u) => u());
}
