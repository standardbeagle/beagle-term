/**
 * Clearing and ignoring what a terminal asks. The daemon that owns the terminal decides and keeps it (`WaitAttention.cs`)
 * and tells every window and phone; this only carries what the user pressed, to that daemon. Nothing is applied here
 * from the answer: the daemon's own report is what changes the views, so two windows cannot end up disagreeing.
 *
 * Neither act touches the terminal or answers anything.
 */
import { tryRequest } from './rpc';
import { processActivity } from './process-activity.svelte';
import { hostKeyOfRoute } from './host-links.svelte';
import { routeToTerminal } from './show-terminal';
import { unplacedLabel, unplacedStore } from './unplaced.svelte';
import { readAttention } from '$lib/utils/ask-attention';
import { hostLabelOf } from '$lib/utils/host-name';

interface Route { sessionManagerId: string; hostKey: string | null }

function routeOf(processId: string): Route | undefined {
  for (const host of unplacedStore.hosts) {
    const p = host.processes.find((x) => x.processId === processId);
    if (!p) continue;
    const sessionManagerId = routeToTerminal(p, host);
    return sessionManagerId ? { sessionManagerId, hostKey: host.key } : undefined;
  }
  const sessionManagerId = processActivity.sessionManagerOf(processId);
  return sessionManagerId ? { sessionManagerId, hostKey: null } : undefined;
}

async function send(processId: string, what: { clear: number } | { ignored: boolean }): Promise<string | null> {
  const route = routeOf(processId);
  if (!route) return 'Its host is not connected to this window. Reconnect it, then press again.';
  const outcome = await tryRequest('process:set-attention', { sessionManagerId: route.sessionManagerId, processId, ...what });
  if (outcome.ok) {
    unplacedStore.changed();
    return null;
  }
  return (outcome.error.payload as { code?: string } | undefined)?.code === 'unsupported' ? olderServer(route.hostKey) : outcome.error.message;
}

/** The daemon has not said which ask it is: a wait it has not looked at yet, or a server from before it did. */
const ASK_NOT_NAMED = 'Its session server has not said yet which question this is. Press again in a moment. If that keeps happening, update the server.';

function olderServer(hostKey: string | null): string {
  const where = hostKey ? `The session server on ${hostLabelOf(hostKey)}` : 'Its session server';
  return `${where} is an older version that cannot clear or ignore this. Update it, then press again.`;
}

/**
 * Hides the ask the user was shown. `ask` is its id as the daemon gave it: one that is over by the time this arrives
 * clears nothing, so a new ask is never hidden by a late press. Resolves to why it could not, or null.
 */
export async function clearAsk(processId: string, ask: number | null): Promise<string | null> {
  // A wait this window put on the terminal itself (a secret's consent): the daemon knows nothing of it. The entry showed
  // that wait's words, not the program's own ask, so the ask stays and shows now.
  if (processActivity.clearHold(processId)) return null;
  if (ask === null) return ASK_NOT_NAMED;
  return send(processId, { clear: ask });
}

/** Ignores the terminal's asks, all of them, until turned back on. Resolves to why it could not, or null. */
export function ignoreTerminal(processId: string, ignored: boolean): Promise<string | null> {
  return send(processId, { ignored });
}

export interface IgnoredTerminal {
  processId: string;
  title: string;
  hostKey: string | null;
}

/** Every terminal the user ignores, whatever it is doing now, so each can be turned back on. */
export function ignoredTerminals(): IgnoredTerminal[] {
  const out = new Map<string, IgnoredTerminal>();
  for (const host of unplacedStore.hosts) {
    for (const p of host.processes) {
      if (!readAttention(p.attention)?.ignored) continue;
      out.set(p.processId, { processId: p.processId, title: unplacedLabel(p), hostKey: host.key });
    }
  }
  const live = new Set(processActivity.ignoredIds());
  for (const id of live) {
    const was = out.get(id);
    const hostKey = was?.hostKey ?? hostKeyOfRoute(processActivity.sessionManagerOf(id)) ?? null;
    out.set(id, { processId: id, title: processActivity.nameOf(id)?.name ?? was?.title ?? 'Terminal', hostKey });
  }
  // The daemon's push is newer than the list of unplaced terminals: one it no longer calls ignored is not.
  for (const id of out.keys()) if (!live.has(id) && processActivity.get(id)) out.delete(id);
  return [...out.values()].sort((a, b) => a.title.localeCompare(b.title));
}
