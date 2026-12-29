/**
 * What the app says about a host, and what it does about one (spec v11 §4.2): the sentence a host
 * note or the banner reads, the acts it offers, the footer strip's phrase, and the reconnect act
 * itself — shared, so the rail and `OverlayStack`'s banner say the same thing and press the same
 * button. A reconnect in flight is ONE state per connection key, read by both.
 *
 * The pure half (labels, sentences, acts, the strip) takes plain facts. The reconnect is a factory
 * over injected dependencies (`createHostReconnect`) so its sequencing is unit-tested with fakes;
 * `hostReconnect()` is the app's instance, bound to the stores on first use.
 */
import { dayTime } from '$lib/utils/formats.svelte';
import { SvelteMap } from 'svelte/reactivity';
import type { SessionManagerState } from '$lib/types/session-models';
import { on } from '$lib/stores/messages';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import {
  connectionStore,
  formatFailureReason,
  processConnectionKey,
  type ConnectionFailureReason,
  type HostSetup,
  type ConnectionStateName
} from '$lib/stores/connection.svelte';

// --- Names ---------------------------------------------------------------------------------------

import { hostLabelOf } from './host-name';
export { hostLabelOf };
import { installOnHost, openWindowsHost } from './host-install';
import { plainInstead, sendHelper } from './first-install';
import { isFirstInstall, TEXT } from './first-install-text';

// --- Sentences -----------------------------------------------------------------------------------

/** The facts a sentence is made of; `ConnectionState` and the rail's `HostCell` both satisfy it. */
export interface HostFacts {
  state: ConnectionStateName;
  attempt?: number | null;
  maxAttempts?: number | null;
  /** A `ConnectionFailureReason`; typed loosely because the rail's host cell carries it as text. */
  failureReason?: ConnectionFailureReason | string | null;
  error?: string | null;
  stageMessage?: string | null;
  /** With failureReason `hostsetupneeded`: what the host lacks and the way out. */
  setup?: HostSetup | null;
  /** Reconnecting, but long absent: probed quietly, minutes apart, until it is back. */
  away?: boolean;
  /** With `away`: when its link was last up, epoch ms. */
  lastSeen?: number | null;
}

/**
 * "last seen 22:14", or "last seen Dec 18, 22:14" on another day. A clock time rather than an age:
 * an away host reports minutes apart, so an age would be wrong between two reports.
 */
export function lastSeenText(at: number | null | undefined, now = new Date()): string | null {
  if (at === null || at === undefined || !Number.isFinite(at)) return null;
  return `last seen ${dayTime(at, now.getTime())}`;
}

/**
 * The one wording of an absent host, after its name: ["away", "last seen 22:14", "trying again"].
 * A host that answers with no session server running says so: probing never starts one, Reconnect does.
 */
export function awayPhrases(f: Pick<HostFacts, 'failureReason' | 'lastSeen'>, now = new Date()): string[] {
  if (f.failureReason === 'daemonnotrunning') return ['no session server running', 'Reconnect now starts one'];
  const seen = lastSeenText(f.lastSeen, now);
  return ['away', ...(seen ? [seen] : []), 'trying again'];
}

export const isHostDown = (s: ConnectionStateName | undefined): boolean => s === 'disconnected' || s === 'failed';
export const isHostBusy = (s: ConnectionStateName | undefined): boolean => s === 'connecting' || s === 'reconnecting';

/** Generic failure texts that say no more than "unreachable" (formatFailureReason's fallbacks). */
const GENERIC_FAILURES = new Set(['Connection failed', 'Disconnected', 'Host unreachable', 'Connection timed out']);

/**
 * A host's state as phrases, joined by a separator where shown: ["Reconnecting to prod-db",
 * "try 3 of 5"]. Empty for a connected host: nothing is wrong, so nothing is said.
 */
export function hostPhrases(label: string, f: HostFacts): string[] {
  switch (f.state) {
    case 'connected':
      return [];
    case 'connecting':
      return f.stageMessage ? [`Connecting to ${label}`, lowerFirst(f.stageMessage)] : [`Connecting to ${label}`];
    case 'reconnecting': {
      if (f.away) {
        const [what, ...rest] = awayPhrases(f);
        return [what === 'away' ? `${label} is away` : `${label}: ${what}`, ...rest];
      }
      const tries = f.attempt ? (f.maxAttempts ? `try ${f.attempt} of ${f.maxAttempts}` : `try ${f.attempt}`) : null;
      return tries ? [`Reconnecting to ${label}`, tries] : [`Reconnecting to ${label}`];
    }
    case 'disconnected':
      return [`${label} unreachable`, 'sessions kept'];
    case 'failed': {
      if (f.failureReason === 'hostsetupneeded' && isFirstInstall(f.setup)) return [`${label}: ${TEXT.phrase}`];
      if (f.failureReason === 'hostsetupneeded')
        return [`${label} needs setup`, ...(f.setup?.reason ? [f.setup.reason] : []), 'sessions kept'];
      if (f.failureReason === 'cancelled') return [`Connecting to ${label} was cancelled`, 'sessions kept'];
      const reason = formatFailureReason({
        state: 'failed',
        failureReason: (f.failureReason ?? undefined) as ConnectionFailureReason | undefined,
        error: f.error ?? undefined
      });
      return GENERIC_FAILURES.has(reason) ? [`${label} unreachable`, 'sessions kept'] : [`${label}: ${reason}`, 'sessions kept'];
    }
  }
}

function lowerFirst(s: string): string {
  const t = s.trim().replace(/\.+$/, '');
  return t.length > 1 && t[1] === t[1].toLowerCase() ? t[0].toLowerCase() + t.slice(1) : t;
}

// --- Acts ----------------------------------------------------------------------------------------

export type HostActName = 'reconnect' | 'reconnect-now' | 'cancel' | 'diagnose' | 'new-desktop' | 'disconnect' | 'connect' | 'copy-command' | 'install' | 'open-ssh' | 'open-psremote' | 'send-helper' | 'plain-ssh';

export interface HostActButton {
  act: HostActName;
  label: string;
  disabled?: boolean;
}

/** What the reconnect act is doing, or what it last concluded, for one key. */
export type HostActView =
  | { phase: 'reconnecting'; startedAt: number }
  | { phase: 'refused'; message: string }
  | { phase: 'nothing-to-reconnect' };

export interface HostNote {
  phrases: string[];
  /** A second line: the backend's allowlisted refusal. */
  message?: string;
  tone: 'warn' | 'err';
  acts: HostActButton[];
}

/**
 * The note a desktop shows for one host (and the banner's text and buttons): null when nothing is
 * wrong. The first act is what Enter does.
 */
export function hostNote(label: string, f: HostFacts | undefined, view?: HostActView): HostNote | null {
  const state = f?.state;
  if (view?.phase === 'nothing-to-reconnect' && state !== 'connected') {
    return {
      phrases: [`Nothing to reconnect: no session is open on ${label}.`],
      tone: 'warn',
      acts: [{ act: 'new-desktop', label: `New desktop on ${label}` }]
    };
  }
  if (view?.phase === 'reconnecting') {
    const phrases = f && f.state !== 'connected' && f.state !== 'disconnected' && f.state !== 'failed'
      ? hostPhrases(label, f)
      : f?.state === 'connected' ? [`Reconnecting to ${label}`, 'restoring sessions'] : [`Reconnecting to ${label}`];
    return {
      phrases,
      tone: 'warn',
      acts: [{ act: 'reconnect', label: 'Reconnecting…', disabled: true }, { act: 'cancel', label: 'Cancel' }]
    };
  }
  if (!f || state === 'connected') return null;
  const phrases = hostPhrases(label, f);
  const message = view?.phase === 'refused' ? view.message : undefined;
  switch (f.state) {
    case 'connecting':
      return { phrases, tone: 'warn', acts: [{ act: 'cancel', label: 'Cancel' }] };
    case 'reconnecting':
      return {
        phrases, message, tone: 'warn',
        acts: [{ act: 'reconnect-now', label: 'Reconnect now' }, { act: 'cancel', label: f.away ? 'Stop trying' : 'Cancel' }]
      };
    default:
      // Nothing is wrong: the user has not said yet how to connect. Two answers, neither of them the default act.
      if (f.failureReason === 'hostsetupneeded' && isFirstInstall(f.setup)) {
        return {
          phrases, message, tone: 'warn',
          acts: [{ act: 'send-helper', label: TEXT.send }, { act: 'plain-ssh', label: TEXT.plain }]
        };
      }
      // A Windows computer: nothing to install or to try again, so what works there comes first.
      if (f.failureReason === 'hostsetupneeded' && f.setup?.kind === 'windowshost') {
        return {
          phrases,
          message: message ?? f.setup.advice ?? undefined,
          tone: 'err',
          acts: [
            ...(f.setup.terminal?.length ? [{ act: 'open-ssh' as const, label: 'Open SSH terminal' }] : []),
            ...(f.setup.psRemoteUri ? [{ act: 'open-psremote' as const, label: 'PowerShell remoting' }] : []),
            { act: 'diagnose', label: 'Diagnose…' }
          ]
        };
      }
      if (f.failureReason === 'hostsetupneeded' && f.setup) {
        const { command, advice } = f.setup;
        return {
          phrases,
          message: message ?? (command ? `Run there, then try again: ${command}` : advice ?? undefined),
          tone: 'err',
          acts: [
            { act: 'reconnect', label: 'Try again' },
            ...(f.setup.sshUri ? [{ act: 'open-ssh' as const, label: 'Connect over SSH' }] : []),
            ...(command ? [{ act: 'copy-command' as const, label: 'Copy command' }] : []),
            ...(command && f.setup.terminal?.length ? [{ act: 'install' as const, label: 'Install it for me…' }] : []),
            { act: 'diagnose', label: 'Diagnose…' }
          ]
        };
      }
      return {
        phrases, message, tone: 'err',
        acts: [{ act: 'reconnect', label: 'Reconnect' }, { act: 'diagnose', label: 'Diagnose…' }]
      };
  }
}

/** Enter on this note answers nothing by itself: the user picks one of its acts. */
export const asksFirst = (note: HostNote): boolean => note.acts[0]?.act === 'send-helper';

const ENTER_VERB: Record<HostActName, string> = {
  reconnect: 'reconnect',
  'reconnect-now': 'reconnect now',
  cancel: 'cancel',
  diagnose: 'diagnose',
  'new-desktop': 'open a new desktop there',
  disconnect: 'disconnect',
  connect: 'connect',
  'copy-command': 'copy the command',
  install: 'install it',
  'open-ssh': 'open a plain SSH terminal',
  'open-psremote': 'use PowerShell remoting',
  // Enter opens the menu with both answers (asksFirst): it never gives one.
  'send-helper': 'choose how to connect',
  'plain-ssh': 'open a plain SSH terminal'
};

/** "Reconnecting to prod-db, try 3 of 5. Enter to reconnect now; menu for more." (§5.3) */
export function hostNoteAccessibleName(note: HostNote): string {
  const said = [...note.phrases.map((p) => p.replace(/\.$/, '')), ...(note.message ? [note.message.replace(/\.$/, '')] : [])].join(', ');
  const primary = note.acts[0];
  const enter = !primary ? '' : primary.disabled ? ` ${primary.label.replace(/…$/, '')}.` : ` Enter to ${ENTER_VERB[primary.act]}`;
  const more = note.acts.length > 1 && !primary?.disabled ? '; menu for more.' : primary && !primary.disabled ? '.' : '';
  return `${said}.${enter}${more}`;
}

// --- The footer strip ----------------------------------------------------------------------------

export interface StripHost {
  key: string;
  label: string;
  /** Undefined for a host nothing has reported on (local, before any event): counted as up. */
  state: ConnectionStateName | undefined;
  failureReason?: string | null;
  /** Reconnecting, but long absent (HostFacts.away). */
  away?: boolean;
  /** Sessions on this host still being brought back after a loss (host-recovery.svelte.ts). */
  recovering?: number;
  /** A configured host that is simply not connected: listed, never reported as a problem. */
  idle?: boolean;
}

const SEVERITY: Record<ConnectionStateName, number> = { connected: 0, connecting: 1, reconnecting: 2, disconnected: 3, failed: 4 };
const STATE_WORD: Record<ConnectionStateName, string> = {
  connected: 'connected',
  connecting: 'connecting',
  reconnecting: 'reconnecting',
  disconnected: 'unreachable',
  failed: 'unreachable'
};

/**
 * One phrase with nothing wrong ("4 hosts connected": one fact, no separator); the worst host and
 * its state otherwise (["prod-db", "reconnecting"]). While the page has no link to the backend
 * nothing it holds about a host is current, so it claims none of them: ["4 hosts", "reconnecting"].
 */
export function stripSummary(hosts: readonly StripHost[], linkDown = false): {
  phrases: string[];
  worst: StripHost | null;
  /** A connected host whose sessions are still coming back, when no host is worse off. */
  restoring: StripHost | null;
} {
  const counted = hosts.filter((h) => !h.idle).length;
  const count = `${counted} ${counted === 1 ? 'host' : 'hosts'}`;
  if (linkDown) return { phrases: [count, 'reconnecting'], worst: null, restoring: null };
  let worst: StripHost | null = null;
  let restoring: StripHost | null = null;
  for (const h of hosts) {
    if (h.idle) continue;
    const s = h.state ?? 'connected';
    if (s === 'connected') {
      if ((h.recovering ?? 0) > (restoring?.recovering ?? 0)) restoring = h;
      continue;
    }
    if (!worst || SEVERITY[s] > SEVERITY[worst.state ?? 'connected']) worst = h;
  }
  const sessions = (n: number) => `${n} ${n === 1 ? 'session' : 'sessions'}`;
  if (worst) {
    // The sessions waiting on it are the reason the state matters: "buildhost2 · reconnecting ·
    // 6 sessions waiting" says what comes back when it does.
    const waiting = worst.recovering ?? 0;
    return {
      phrases: [worst.label, worst.away ? 'away' : worst.failureReason === 'hostsetupneeded' ? 'needs setup' : STATE_WORD[worst.state!], ...(waiting > 0 ? [`${sessions(waiting)} waiting`] : [])],
      worst,
      restoring: null
    };
  }
  if (restoring) return { phrases: [restoring.label, `restoring ${sessions(restoring.recovering!)}`], worst: null, restoring };
  return { phrases: [`${count} connected`], worst: null, restoring: null };
}

// --- The reconnect act ---------------------------------------------------------------------------

export type ReconnectOutcome =
  /** The connection reports connected and every session this page holds on it is connected. */
  | 'connected'
  /** The backend refused `sm:reconnect` (its allowlisted message is in the view). */
  | 'refused'
  /** No session manager on the key and nothing cached to retry. */
  | 'nothing-to-reconnect'
  /** The attempt the backend started ended without a connection. */
  | 'failed'
  /** Neither came back inside the connect budget. */
  | 'timed-out'
  | 'cancelled'
  /** One is already in flight for this key; nothing was sent. */
  | 'already-reconnecting';

export interface HostReconnectDeps {
  /** Every manager on the key, the page's own in desktop order first. */
  managersOn(key: string): string[];
  /** The managers this page's open processes hold on the key: all must connect for "usable". */
  heldManagersOn(key: string): string[];
  managerState(id: string): SessionManagerState | undefined;
  connectionState(key: string): ConnectionStateName | undefined;
  /** `sm:reconnect`, awaited: ok once the backend has started an attempt. */
  smReconnect(id: string): Promise<{ ok: true } | { ok: false; message: string }>;
  /** The user asks for the host again: no earlier Cancel of it, or of a session on it, ends what starts now. */
  askedAgain?(key: string): void;
  /** `connection:reconnect`: whether the backend had anything to retry. */
  connectionReconnect(key: string): Promise<boolean>;
  /**
   * Re-runs the connect of every pane on the key whose connect failed (restore's retries): the
   * panes of a host that was down at startup hold no session, so there is no manager to reconnect
   * and the backend has no loop to restart. Answers how many were retried.
   */
  retryFailedConnectsOn?(key: string): number;
  /** The host is back with nothing of this window's open on it: what it has is read again, so the rail shows it. */
  relist?(key: string): void;
  /** The backend half of Cancel. */
  cancelBackend(key: string, managerId: string | undefined, state: ConnectionStateName | undefined): void;
  /** `connection:detach`: whether the backend accepted it. */
  disconnectBackend(key: string): Promise<boolean>;
  now?: () => number;
  setTimeout?: (fn: () => void, ms: number) => unknown;
  clearTimeout?: (id: unknown) => void;
  /** Timing; production values by default. */
  pollMs?: number;
  /** How long after the connection is back a manager may stay unconnected before it is sent its own. */
  graceMs?: number;
  /** How long one straggler's own reconnect is waited for. */
  stragglerMs?: number;
  /** The whole act's bound: the longest connect budget (WSL, 180s). */
  boundMs?: number;
}

export const RECONNECT_GRACE_MS = 5_000;
export const RECONNECT_BOUND_MS = 180_000;

export function createHostReconnect(deps: HostReconnectDeps) {
  const now = deps.now ?? Date.now;
  const setT = deps.setTimeout ?? ((fn: () => void, ms: number) => setTimeout(fn, ms));
  const clearT = deps.clearTimeout ?? ((id: unknown) => clearTimeout(id as ReturnType<typeof setTimeout>));
  const pollMs = deps.pollMs ?? 250;
  const graceMs = deps.graceMs ?? RECONNECT_GRACE_MS;
  const stragglerMs = deps.stragglerMs ?? 30_000;
  const boundMs = deps.boundMs ?? RECONNECT_BOUND_MS;

  /** Shared by every surface: the banner and the rail read the same entry. */
  const views = new SvelteMap<string, HostActView>();
  const inFlight = new Map<string, { cancelled: boolean; wake: () => void }>();

  /** Resolves when `ready()` is true, the act is cancelled, or `ms` passes. Polls: the stores
   *  update in their own message handlers, and a poll never reads one mid-update. */
  function waitFor(ready: () => boolean, ms: number, ctl: { cancelled: boolean; wake: () => void }): Promise<boolean> {
    return new Promise((resolve) => {
      const until = now() + ms;
      let timer: unknown = null;
      const check = () => {
        timer = null;
        if (ctl.cancelled) return resolve(false);
        if (ready()) return resolve(true);
        if (now() >= until) return resolve(false);
        timer = setT(check, Math.min(pollMs, Math.max(0, until - now())));
      };
      ctl.wake = () => {
        if (timer !== null) clearT(timer);
        check();
      };
      check();
    });
  }

  function connectionUp(key: string, first: string | undefined): boolean {
    const cs = deps.connectionState(key);
    if (cs !== undefined) return cs === 'connected';
    // Nothing has reported on the key (a host only the page's own manager knows): its manager says.
    if (first) return deps.managerState(first) === 'connected';
    // Retried pane connects: up once the sessions they made are.
    const held = deps.heldManagersOn(key);
    return held.length > 0 && held.every((id) => deps.managerState(id) === 'connected');
  }

  function stragglersOn(key: string): string[] {
    return deps.heldManagersOn(key).filter((id) => deps.managerState(id) !== 'connected');
  }

  async function sequence(
    key: string,
    first: string | undefined,
    ctl: { cancelled: boolean; wake: () => void }
  ): Promise<ReconnectOutcome> {
    const deadline = now() + boundMs;
    const left = () => Math.max(0, deadline - now());

    // 1. The attempt the backend started ends one way or the other. A failure is read from the
    //    manager it was started for: `sm:reconnect` reports `reconnecting` before it answers, and
    //    `failed` (or `disconnected`, when cancelled elsewhere) if the attempt ends without a link.
    let sawAttempt = false;
    let failed = false;
    const up = await waitFor(() => {
      if (connectionUp(key, first)) return true;
      const ms = first ? deps.managerState(first) : undefined;
      const cs = deps.connectionState(key);
      if (ms === 'reconnecting' || cs === 'reconnecting' || cs === 'connecting') sawAttempt = true;
      // With no manager (retried pane connects) the connection's own state is the verdict.
      const down = first ? ms === 'failed' || ms === 'disconnected' : cs === 'failed' || cs === 'disconnected';
      if (sawAttempt && down && cs !== 'reconnecting' && cs !== 'connecting') {
        failed = true;
        return true;
      }
      return false;
    }, left(), ctl);
    if (ctl.cancelled) return 'cancelled';
    if (failed) return 'failed';
    if (!up) return 'timed-out';

    // 2. Usable: every session the page holds on the key is connected. One reconnect usually
    //    brings the others back (the page re-binds them when the connection returns); a manager
    //    still down after the grace period is sent its own, one at a time.
    const settled = await waitFor(() => stragglersOn(key).length === 0, Math.min(graceMs, left()), ctl);
    if (ctl.cancelled) return 'cancelled';
    if (settled) return 'connected';

    const tried = new Set<string>();
    while (left() > 0) {
      const next = stragglersOn(key).find((id) => !tried.has(id));
      if (!next) break;
      tried.add(next);
      const r = await deps.smReconnect(next).catch(() => ({ ok: false as const, message: '' }));
      if (ctl.cancelled) return 'cancelled';
      if (!r.ok) continue;
      await waitFor(
        () => deps.managerState(next) === 'connected' || !deps.heldManagersOn(key).includes(next),
        Math.min(stragglerMs, left()),
        ctl
      );
      if (ctl.cancelled) return 'cancelled';
    }
    if (stragglersOn(key).length === 0 && connectionUp(key, first)) return 'connected';
    return left() > 0 ? 'failed' : 'timed-out';
  }

  /**
   * Reconnects a host (spec §4.2). The caller's own manager goes first — the banner passes its
   * pane's, a rail row its desktop's, the popover nothing — and ONE manager is sent, not every
   * manager. Settles when the host is usable, not when the backend acknowledges: that
   * acknowledgement only says an attempt started. While it runs the key's view is `reconnecting`
   * and a second call sends nothing.
   */
  async function reconnectHost(key: string, preferSessionManagerId?: string | null): Promise<ReconnectOutcome> {
    if (inFlight.has(key)) return 'already-reconnecting';
    const ctl = { cancelled: false, wake: () => {} };
    inFlight.set(key, ctl);
    views.set(key, { phase: 'reconnecting', startedAt: now() });
    deps.askedAgain?.(key);
    let outcome: ReconnectOutcome = 'failed';
    try {
      const sms = deps.managersOn(key);
      const first = sms.find((id) => id === preferSessionManagerId) ?? sms[0];
      if (first) {
        const r = await deps.smReconnect(first).catch((e: unknown) => ({
          ok: false as const,
          message: e instanceof Error ? e.message : 'The reconnect request failed'
        }));
        if (!r.ok) {
          outcome = 'refused';
          views.set(key, { phase: 'refused', message: r.message || 'The reconnect was refused' });
          return outcome;
        }
      } else {
        // A host the user disconnected refuses every connect until this reaches the backend, the panes' included.
        const lifted = deps.connectionState(key) === 'disconnected'
          ? await deps.connectionReconnect(key).catch(() => false) : null;
        const retried = deps.retryFailedConnectsOn?.(key) ?? 0;
        const triggered = retried > 0 || (lifted ?? await deps.connectionReconnect(key).catch(() => false));
        if (!triggered) {
          outcome = 'nothing-to-reconnect';
          views.set(key, { phase: 'nothing-to-reconnect' });
          return outcome;
        }
      }
      if (ctl.cancelled) return (outcome = 'cancelled');
      outcome = await sequence(key, first, ctl);
      if (outcome === 'connected' && deps.heldManagersOn(key).length === 0) deps.relist?.(key);
      return outcome;
    } finally {
      inFlight.delete(key);
      if (outcome !== 'refused' && outcome !== 'nothing-to-reconnect' && views.get(key)?.phase === 'reconnecting') {
        views.delete(key);
      }
    }
  }

  /** Ends the act (if one runs) and asks the backend to stop what it is attempting. */
  function cancelHost(key: string, preferSessionManagerId?: string | null): void {
    const ctl = inFlight.get(key);
    if (ctl) {
      ctl.cancelled = true;
      ctl.wake();
    }
    const sms = deps.managersOn(key);
    const manager = sms.find((id) => id === preferSessionManagerId) ?? sms[0];
    deps.cancelBackend(key, manager, deps.connectionState(key));
    if (views.get(key)?.phase === 'reconnecting') views.delete(key);
  }

  /**
   * Disconnects a host on purpose (§4.2). A reconnect act still running for it is ended without
   * asking the backend to cancel anything: `connection:detach` cancels the connect and the
   * reconnect loop itself, and a Cancel sent beside it would report the loop as given up.
   */
  async function disconnectHost(key: string): Promise<boolean> {
    const ctl = inFlight.get(key);
    if (ctl) {
      ctl.cancelled = true;
      ctl.wake();
    }
    views.delete(key);
    return deps.disconnectBackend(key).catch(() => false);
  }

  return {
    reconnectHost,
    cancelHost,
    disconnectHost,
    view: (key: string): HostActView | undefined => views.get(key),
    isReconnecting: (key: string): boolean => views.get(key)?.phase === 'reconnecting',
    /** Forgets a concluded outcome (the user acted on it, e.g. made a desktop on the host). */
    clearOutcome(key: string) {
      if (views.get(key)?.phase !== 'reconnecting') views.delete(key);
    },
    /** Test seam. */
    get pendingKeys(): string[] {
      return [...inFlight.keys()];
    }
  };
}

export type HostReconnect = ReturnType<typeof createHostReconnect>;

// --- The app's instance ----------------------------------------------------------------------------

/**
 * The managers this page's open desktops hold on a key, in desktop and process order. Not a retired one: asking it to
 * reconnect is only refused.
 */
function heldManagersOn(key: string): string[] {
  const out: string[] = [];
  for (const d of desktopStore.desktops) {
    for (const p of d.processes) {
      if (!p.sessionManagerId || out.includes(p.sessionManagerId)) continue;
      if (sessionManagerStore.getSessionManager(p.sessionManagerId)?.state === 'retired') continue;
      if (processConnectionKey(p) === key) out.push(p.sessionManagerId);
    }
  }
  return out;
}

/**
 * The manager a desktop's own act passes for a host (§4.2): its foreground process's when that is
 * on the host, else its first process's on the host.
 */
export function preferredManagerFor(desktopId: string, key: string): string | undefined {
  const d = desktopStore.desktops.find((x) => x.id === desktopId);
  if (!d) return undefined;
  const fg = d.processes.find((p) => p.id === d.foregroundProcessId);
  if (fg?.sessionManagerId && processConnectionKey(fg) === key) return fg.sessionManagerId;
  return d.processes.find((p) => p.sessionManagerId && processConnectionKey(p) === key)?.sessionManagerId;
}

/**
 * The URI a host was connected by: a session manager's on the key, else a process recorded
 * against it, else the one its listing was asked by. What `New desktop on <host>` and Diagnose need; the key alone cannot say the scheme.
 */
export function hostUriOf(key: string): string | undefined {
  for (const sm of sessionManagerStore.managersOn(key)) if (sm.connectionUri) return sm.connectionUri;
  for (const d of desktopStore.desktops) {
    for (const p of d.processes) {
      if (p.source?.uri && processConnectionKey(p) === key) return p.source.uri;
    }
  }
  return hostDesktopsStore.listingFor(key)?.uri ?? pinnedHosts.get(key)?.uri;
}

export interface HostActContext {
  /** The desktop whose row the act came from: its manager on the host goes first (§4.2). */
  desktopId?: string;
  /** The banner's own manager, when the act came from it. */
  preferSessionManagerId?: string;
  /** Opens the connection doctor for a host URI. */
  diagnose?: (uri: string) => void;
  /** Makes a desktop on a host URI and opens it. */
  newDesktop?: (uri: string) => void;
  /** Asks the user before a Disconnect; absent, the act goes ahead. */
  confirm?: (message: string) => boolean;
  /** The host's name for the question; the key's own label otherwise. */
  label?: string;
}

/** What Disconnect asks before it acts. The sessions are the daemon's and survive it. */
export function disconnectQuestion(label: string): string {
  return `Disconnect ${label}? Its sessions keep running there; Reconnect picks them up again.`;
}

/** Performs one of a host note's acts. The one place the rail, the popover and a menu press them. */
export function performHostAct(act: HostActName, key: string, ctx: HostActContext = {}): void {
  const acts = hostReconnect();
  const prefer = ctx.preferSessionManagerId ?? (ctx.desktopId ? preferredManagerFor(ctx.desktopId, key) : undefined);
  switch (act) {
    case 'reconnect':
    case 'reconnect-now':
      void acts.reconnectHost(key, prefer);
      return;
    case 'cancel':
      acts.cancelHost(key, prefer);
      return;
    case 'diagnose': {
      const uri = hostUriOf(key);
      if (uri) ctx.diagnose?.(uri);
      return;
    }
    case 'new-desktop': {
      const uri = hostUriOf(key);
      if (!uri) return;
      acts.clearOutcome(key);
      ctx.newDesktop?.(uri);
      return;
    }
    case 'connect': {
      // A configured host nothing is connected to: listing its desktops is what connects it, and
      // what the rail then shows ("On <host>"). The user's act; a pinned host never connects alone.
      const uri = hostUriOf(key);
      if (!uri) return;
      acts.clearOutcome(key);
      void hostDesktopsStore.refresh(key, { uri, label: ctx.label ?? pinnedHosts.get(key)?.label ?? null }, true);
      return;
    }
    case 'copy-command': {
      const command = connectionStore.getConnectionState(key)?.setup?.command;
      if (command) void navigator.clipboard?.writeText(command);
      return;
    }
    case 'install': {
      const setup = connectionStore.getConnectionState(key)?.setup;
      if (setup) installOnHost(ctx.label ?? hostLabelOf(key), setup.command, setup.terminal, ctx.confirm);
      return;
    }
    case 'open-ssh':
    case 'open-psremote': {
      const setup = connectionStore.getConnectionState(key)?.setup;
      if (setup) openWindowsHost(act === 'open-ssh' ? 'ssh' : 'psremote', ctx.label ?? hostLabelOf(key), setup);
      return;
    }
    case 'send-helper':
      void sendHelper(key, ctx.label ?? hostLabelOf(key), () => void acts.reconnectHost(key, prefer));
      return;
    case 'plain-ssh':
      void plainInstead(key, ctx.label ?? hostLabelOf(key));
      return;
    case 'disconnect': {
      if (ctx.confirm && !ctx.confirm(disconnectQuestion(ctx.label ?? hostLabelOf(key)))) return;
      void acts.disconnectHost(key);
      return;
    }
  }
}

let app: HostReconnect | null = null;

export function hostReconnect(): HostReconnect {
  if (app) return app;
  app = createHostReconnect({
    managersOn(key) {
      const held = heldManagersOn(key);
      for (const sm of sessionManagerStore.managersOn(key)) if (!held.includes(sm.id)) held.push(sm.id);
      return held;
    },
    heldManagersOn,
    managerState: (id) => sessionManagerStore.getSessionManager(id)?.state,
    connectionState: (key) => connectionStore.getConnectionState(key)?.state,
    smReconnect: (id) => sessionManagerStore.reconnect(id),
    relist(key) {
      const uri = hostUriOf(key);
      if (uri) void hostDesktopsStore.refresh(key, { uri, label: null });
    },
    retryFailedConnectsOn(key) {
      let n = 0;
      for (const d of desktopStore.desktops) {
        for (const p of d.processes) {
          if (p.sessionManagerId || processConnectionKey(p) !== key) continue;
          if (!restoreStatus.connectFailure(p.id)) continue;
          restoreStatus.retryConnect(p.id);
          n++;
        }
      }
      return n;
    },
    askedAgain(key) {
      connectionStore.askedAgain(key);
      for (const sm of sessionManagerStore.managersOn(key)) sessionManagerStore.askedAgain(sm.id);
    },
    connectionReconnect: (key) => connectionStore.reconnect(key),
    cancelBackend(key, managerId, state) {
      if (state === 'connecting') connectionStore.cancelConnect(key);
      // `sm:cancel-reconnect` ends both the attempt in flight and the loop; the by-key message
      // ends only the loop, so it is the fallback for a key with no manager.
      else if (managerId) sessionManagerStore.cancelReconnect(managerId);
      else connectionStore.cancelReconnect(key);
    },
    disconnectBackend: (key) => connectionStore.disconnect(key)
  });
  // What a host lacked is installed (the backend keeps asking it): connect, as Try again would.
  const acts = app;
  on<{ connectionKey?: string }>('connection:setupResolved', (p) => {
    const key = p?.connectionKey;
    if (key && connectionStore.getConnectionState(key)?.failureReason === 'hostsetupneeded') void acts.reconnectHost(key);
  });
  return app;
}
