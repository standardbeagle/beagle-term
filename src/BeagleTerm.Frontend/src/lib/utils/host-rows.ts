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
import { shutdownAlerts } from '$lib/stores/shutdown-alerts.svelte';
import { replaceFlows } from '$lib/stores/replace-flows.svelte';
import { hostFlowPhrase, type ReplaceFlow } from './replace-flow';
import { managerConnectionKey } from '$lib/utils/connection';
import { hostLabelOf, hostNote, isHostDown, type HostActButton, type HostActView } from './connection-summary';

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
}

export interface HostRow {
  key: string;
  label: string;
  state: ConnectionStateName;
  phrases: string[];
  /** The listing's status when it is not simply ok: what `host-status` says. */
  status: string | null;
  /** Why the host is down, for the strip's word (it answers and needs setup, or it is unreachable). */
  failureReason?: string | null;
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
  const state = f.state ?? 'connected';
  const local = f.key === LOCAL_CONNECTION_KEY;
  let phrases: string[];
  if (state === 'failed' && f.failureReason === 'hostsetupneeded') {
    phrases = ['needs setup', ...(f.setup?.reason ? [f.setup.reason] : [])];
  } else if (isHostDown(state)) {
    phrases = f.sessions > 0 ? ['unreachable', `${plural(f.sessions, 'session')} kept`] : ['unreachable'];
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
  return { key: f.key, label: f.label, state, phrases, status, canCreate, acts, ...(f.failureReason ? { failureReason: f.failureReason } : {}) };
}

/** Local first, then by label. */
export function buildHostRows(facts: readonly HostRowFacts[]): HostRow[] {
  return facts
    .map(buildHostRow)
    .sort((a, b) => (a.key === LOCAL_CONNECTION_KEY ? -1 : b.key === LOCAL_CONNECTION_KEY ? 1 : a.label.localeCompare(b.label)));
}

/** Every host this window knows, from the stores. Read inside a `$derived`. */
export function appHostFacts(view: (key: string) => HostActView | undefined): HostRowFacts[] {
  const keys = new Set<string>([LOCAL_CONNECTION_KEY]);
  const labels = new Map<string, string>();
  for (const key of connectionStore.connectionStates.keys()) keys.add(key);
  for (const sm of sessionManagerStore.sessionManagers.values()) {
    if (sm.connectionKind === 'local') continue;
    const key = managerConnectionKey(sm);
    if (!key) continue;
    keys.add(key);
    if (sm.hostLabel && !labels.has(key)) labels.set(key, sm.hostLabel);
  }
  for (const l of Object.values(hostDesktopsStore.listings)) {
    keys.add(l.key);
    if (l.label && !labels.has(l.key)) labels.set(l.key, l.label);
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
      openDesktops: openOn.get(key) ?? 0,
      notOpen: listing ? listing.desktops.filter((d) => !openIds.has(d.id)).length : null,
      sessions: sessionsOn.get(key) ?? 0,
      listing: listing?.status,
      view: view(key),
      replacesWhenIdle: replacesWhenIdle(key),
      replaceFlow: replaceFlows.flowFor(key)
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
