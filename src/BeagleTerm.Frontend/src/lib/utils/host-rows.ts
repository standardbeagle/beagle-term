/**
 * The footer's connection strip and its popover (spec v11 §4.2): every host this window knows,
 * one row each, with what is open on it and what can be done about it.
 *
 * `buildHostRows` is pure over plain facts; `appHostRows` gathers those facts from the stores and
 * is meant to be read inside a `$derived`.
 */
import type { ConnectionStateName, HostSetup } from '$lib/stores/connection.svelte';
import { connectionStore, processConnectionKey, LOCAL_CONNECTION_KEY } from '$lib/stores/connection.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { hostDesktopsStore, type HostStatus } from '$lib/stores/host-desktops.svelte';
import { pinnedHosts } from '$lib/stores/pinned-hosts.svelte';
import { shutdownAlerts } from '$lib/stores/shutdown-alerts.svelte';
import { replaceFlows } from '$lib/stores/replace-flows.svelte';
import { hostFlowPhrase, type ReplaceFlow } from './replace-flow';
import { managerConnectionKey } from '$lib/utils/connection';
import { isFirstInstall, TEXT } from './first-install-text';
import { awayPhrases, hostLabelOf, hostNote, isHostDown, type HostActButton, type HostActView } from './connection-summary';

export interface HostRowFacts {
  key: string;
  label: string;
  /** Undefined when nothing has reported on the host: counted as connected. */
  state: ConnectionStateName | undefined;
  attempt?: number | null;
  maxAttempts?: number | null;
  stageMessage?: string | null;
  failureReason?: string | null;
  setup?: HostSetup | null;
  error?: string | null;
  away?: boolean;
  lastSeen?: number | null;
  /** Desktops open here with work on the host. */
  openDesktops: number;
  /** The host's own desktops not open here; null when it has not been listed. */
  notOpen: number | null;
  /** Processes on the host across the desktops open here: what a down host keeps. */
  sessions: number;
  /** How the host's listing went; undefined for local and for a host never listed. */
  listing: HostStatus | undefined;
  /** The reconnect act's view for the key. */
  view?: HostActView;
  /** Its session server is replaced once its terminals are idle (the daemon's until-idle plan, or this page's wait). */
  replacesWhenIdle?: boolean;
  /** The Drain → Replace → Continue flow on the host, when one is under way: its phase and counts. */
  replaceFlow?: Pick<ReplaceFlow, 'phase' | 'held' | 'working' | 'needsInput'>;
  /** Its place in the configured list, when the host is configured to always show (pinned-hosts). */
  pinnedOrder?: number;
}

export interface HostRow {
  key: string;
  label: string;
  state: ConnectionStateName;
  /** Configured to always show: listed whether or not anything is open or connected there. */
  pinned: boolean;
  /**
   * A configured host nothing has connected to and nothing waits on: "not connected", offered
   * Connect and New desktop. Never a problem — the strip does not report it as one.
   */
  idle: boolean;
  /** Its place in the configured order (pinned only). */
  order?: number;
  phrases: string[];
  /** The listing's status when it is not simply ok: what `host-status` says. */
  status: string | null;
  /** Why the host is down, for the strip's word (it answers and needs setup, or it is unreachable). */
  failureReason?: string | null;
  /** Reconnecting, but long absent: probed quietly until it is back. */
  away?: boolean;
  /** "New desktop on <host>" can be pressed. */
  canCreate: boolean;
  acts: HostActButton[];
}

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

export function listingStatusText(status: HostStatus | undefined): string | null {
  switch (status) {
    case 'loading': return 'checking…';
    case 'unreachable': return 'unreachable';
    case 'unsupported': return 'cannot own desktops yet';
    default: return null;
  }
}

export function buildHostRow(f: HostRowFacts): HostRow {
  const local = f.key === LOCAL_CONNECTION_KEY;
  const pinned = !local && f.pinnedOrder !== undefined;
  // A configured host with nothing open on it that is not connected — never connected, or disconnected —
  // is simply not connected, which is not a fault. One that FAILED says so; one with sessions open
  // here is down with work waiting, and keeps the unreachable row and its Reconnect.
  const idle = pinned && f.openDesktops === 0 && f.sessions === 0 && (f.state === undefined || f.state === 'disconnected');
  if (idle) {
    return {
      key: f.key, label: f.label, state: 'disconnected', pinned, idle, order: f.pinnedOrder,
      phrases: ['not connected'], status: null, canCreate: true,
      acts: [{ act: 'connect', label: 'Connect' }]
    };
  }
  const state = f.state ?? 'connected';
  let phrases: string[];
  if (state === 'failed' && f.failureReason === 'hostsetupneeded' && isFirstInstall(f.setup)) {
    phrases = [TEXT.phrase];
  } else if (state === 'failed' && f.failureReason === 'hostsetupneeded') {
    phrases = ['needs setup', ...(f.setup?.reason ? [f.setup.reason] : [])];
  } else if (isHostDown(state)) {
    phrases = f.sessions > 0 ? ['unreachable', `${plural(f.sessions, 'session')} kept`] : ['unreachable'];
  } else if (state === 'reconnecting' && f.away) {
    phrases = awayPhrases(f);
  } else if (state === 'reconnecting') {
    phrases = f.attempt ? ['reconnecting', f.maxAttempts ? `try ${f.attempt} of ${f.maxAttempts}` : `try ${f.attempt}`] : ['reconnecting'];
  } else if (state === 'connecting') {
    phrases = ['connecting'];
  } else if (local) {
    phrases = [`${plural(f.openDesktops, 'desktop')} open`];
  } else {
    phrases = [];
    if (f.openDesktops > 0) phrases.push(`${f.openDesktops} open`);
    if (f.notOpen) phrases.push(`${f.notOpen} not open here`);
    if (phrases.length === 0) phrases.push(f.notOpen === null ? 'connected' : 'no desktops');
  }
  // The replace flow's phase, said on the host: "draining: 3 held, 2 working", "replacing server", "continued on the new
  // server". A drain this page only knows of from the plan (no flow reported yet) still says it drains.
  const flowPhrase = f.replaceFlow ? hostFlowPhrase(f.replaceFlow) : null;
  if (flowPhrase && (f.replaceFlow?.phase === 'replace' || !isHostDown(state))) phrases.push(flowPhrase);
  else if (f.replacesWhenIdle && !isHostDown(state)) phrases.push('draining before replace');
  // The acts a host note would offer for this state, minus Diagnose: the popover is a list, and
  // Diagnose is one row-menu or note away. A connected host has no note; its act is Disconnect
  // (§4.2), which asks first.
  const note = local ? null : hostNote(f.label, { ...f, state }, f.view);
  const acts = (note?.acts ?? []).filter((a) => a.act !== 'diagnose' && a.act !== 'new-desktop');
  if (!local && state === 'connected' && acts.length === 0) acts.push({ act: 'disconnect', label: 'Disconnect…' });
  const status = local ? null : listingStatusText(f.listing);
  const canCreate = local || (state === 'connected' && f.listing === 'ok');
  return {
    key: f.key, label: f.label, state, pinned, idle: false, order: f.pinnedOrder, phrases, status, canCreate, acts,
    ...(f.failureReason ? { failureReason: f.failureReason } : {}),
    ...(f.away ? { away: true } : {})
  };
}

/**
 * Local first; then the configured hosts in their configured order (never the order they happened to
 * connect in); then every other host by label.
 */
export function buildHostRows(facts: readonly HostRowFacts[]): HostRow[] {
  return facts.map(buildHostRow).sort((a, b) => {
    if (a.key === LOCAL_CONNECTION_KEY) return -1;
    if (b.key === LOCAL_CONNECTION_KEY) return 1;
    if (a.pinned !== b.pinned) return a.pinned ? -1 : 1;
    if (a.pinned && b.pinned) return (a.order ?? 0) - (b.order ?? 0);
    return a.label.localeCompare(b.label);
  });
}

/** Every host this window knows, from the stores. Read inside a `$derived`. */
export function appHostFacts(view: (key: string) => HostActView | undefined): HostRowFacts[] {
  const keys = new Set<string>([LOCAL_CONNECTION_KEY]);
  const labels = new Map<string, string>();
  for (const key of connectionStore.connectionStates.keys()) keys.add(key);
  for (const sm of sessionManagerStore.sessionManagers.values()) {
    if (sm.connectionKind === 'local' || sm.state === 'retired') continue;
    const key = managerConnectionKey(sm);
    if (!key) continue;
    keys.add(key);
    if (sm.hostLabel && !labels.has(key)) labels.set(key, sm.hostLabel);
  }
  for (const l of Object.values(hostDesktopsStore.listings)) {
    keys.add(l.key);
    if (l.label && !labels.has(l.key)) labels.set(l.key, l.label);
  }
  // Configured hosts are listed whatever is open or connected; their configured name is the label.
  const pinnedOrder = new Map<string, number>();
  for (const p of pinnedHosts.list()) {
    keys.add(p.key);
    pinnedOrder.set(p.key, p.order);
    if (p.label) labels.set(p.key, p.label);
  }

  const openIds = new Set<string>();
  const openOn = new Map<string, number>();
  const sessionsOn = new Map<string, number>();
  for (const d of desktopStore.desktops) {
    openIds.add(d.id);
    const on = new Set<string>();
    for (const p of d.processes) {
      const key = processConnectionKey(p);
      keys.add(key);
      on.add(key);
      sessionsOn.set(key, (sessionsOn.get(key) ?? 0) + 1);
    }
    if (on.size === 0) on.add(LOCAL_CONNECTION_KEY);
    for (const key of on) openOn.set(key, (openOn.get(key) ?? 0) + 1);
  }

  const out: HostRowFacts[] = [];
  for (const key of keys) {
    const cs = connectionStore.getConnectionState(key);
    const listing = hostDesktopsStore.listings[key];
    out.push({
      key,
      label: hostLabelOf(key, labels.get(key)),
      state: cs?.state,
      attempt: cs?.attempt ?? null,
      maxAttempts: cs?.maxAttempts ?? null,
      stageMessage: cs?.stageMessage ?? null,
      failureReason: cs?.failureReason ?? null,
      setup: cs?.setup ?? null,
      error: cs?.error ?? null,
      away: cs?.away,
      lastSeen: cs?.lastSeen ?? null,
      openDesktops: openOn.get(key) ?? 0,
      notOpen: listing ? listing.desktops.filter((d) => !openIds.has(d.id)).length : null,
      sessions: sessionsOn.get(key) ?? 0,
      listing: listing?.status,
      view: view(key),
      replacesWhenIdle: replacesWhenIdle(key),
      replaceFlow: replaceFlows.flowFor(key),
      pinnedOrder: pinnedOrder.get(key)
    });
  }
  return out;
}

/** A replace of the key's server waits for its terminals to go idle: the daemon says so, or this page started one. */
function replacesWhenIdle(key: string): boolean {
  const plan = shutdownAlerts.get(key);
  if (plan?.action === 'replace' && plan.untilIdle && plan.state === 'pending') return true;
  return connectionStore.replacements?.get(key)?.phase === 'waiting';
}
