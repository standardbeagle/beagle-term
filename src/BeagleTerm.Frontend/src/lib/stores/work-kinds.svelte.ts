/**
 * What kind of work each background command and job is, as the session server on its host says
 * (`process.describeWork`, the daemon's `WorkKindRule`). Asked once per command line and kept: the answer depends on
 * the command, its folder and that host's config, none of which change while it runs. Until it is known, and with a
 * session server too old to say, a command is a plain one (work-items.ts `parseWorkDescription`).
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { parseWorkDescription, type WorkDescription } from '$lib/utils/work-items';

export interface WorkAsk {
  sessionManagerId: string | null;
  command: string;
  cwd: string | null;
  job: boolean;
}

/** The daemon answers at most this many in one request (`ProcessRpcHandler.MaxDescribed`). */
export const MAX_ASKED = 128;
/** Answers kept. A page lives for weeks and command lines are many; the oldest go first. */
const MAX_KEPT = 512;

const keyOf = (a: WorkAsk) => JSON.stringify([a.sessionManagerId, a.job, a.cwd, a.command]);

function createWorkKinds() {
  let known = $state.raw<ReadonlyMap<string, WorkDescription>>(new Map());
  const asking = new Set<string>();
  let generation = 0;

  async function askHost(sessionManagerId: string | null, asks: readonly WorkAsk[]): Promise<void> {
    const mine = generation;
    const outcome = await tryRequest<{ result?: { kinds?: Record<string, unknown> } }>('process:describe-work', {
      sessionManagerId,
      items: asks.map((a, i) => ({ key: String(i), command: a.command, ...(a.cwd ? { cwd: a.cwd } : {}), ...(a.job ? { job: true } : {}) }))
    });
    if (mine !== generation) return;
    for (const a of asks) asking.delete(keyOf(a));
    // Not answered: the next change of the list asks again, so a link that was down costs nothing for good.
    if (!outcome.ok) return;
    const kinds = outcome.value.result?.kinds ?? {};
    const next = [...known, ...asks.map((a, i) => [keyOf(a), parseWorkDescription(kinds[String(i)])] as const)];
    known = new Map(next.slice(-MAX_KEPT));
    flushSync();
  }

  return {
    of(ask: WorkAsk): WorkDescription {
      return known.get(keyOf(ask)) ?? { ...parseWorkDescription(null), kind: ask.job ? 'job' : 'command' };
    },
    /** Asks for the ones not known and not already asked for, each host for its own. */
    ask(asks: readonly WorkAsk[]): void {
      const byHost = new Map<string | null, WorkAsk[]>();
      for (const a of asks) {
        const key = keyOf(a);
        if (known.has(key) || asking.has(key)) continue;
        asking.add(key);
        byHost.set(a.sessionManagerId, [...(byHost.get(a.sessionManagerId) ?? []), a]);
      }
      for (const [host, of] of byHost) for (let i = 0; i < of.length; i += MAX_ASKED) void askHost(host, of.slice(i, i + MAX_ASKED));
    },
    /** Test reset. */
    reset(): void {
      generation += 1;
      asking.clear();
      known = new Map();
    }
  };
}

export const workKinds = createWorkKinds();
