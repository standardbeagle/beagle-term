/**
 * The agents an answer to costs a re-read of their whole context, because they rested past their prompt cache's lifetime
 * (docs/features/prompt-cache-warning.md). Each host's daemon decides that and says it whole: `process:promptCaches` lists it,
 * `process:promptCache` replaces it on every change. Nothing here decides anything, and nothing keeps a timer.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';

export interface PromptCacheRecord {
  /** The terminal's or chat's process id; an ACP chat's is `acp-<session id>`, as on its posts. */
  agentId: string;
  /** A turn runs and waits on nobody: a new message costs nothing the turn does not. An answer to its question still does. */
  working: boolean;
  /** `lapsing`: an answer is cheap until `warmUntil`. `lapsed`: it is not. */
  state: 'lapsing' | 'lapsed';
  /** By this page's clock, as `warmUntil`. */
  repliedAt: number;
  warmUntil: number | null;
  /** Null when the agent does not say. */
  contextTokens: number | null;
}

export interface PromptCacheList {
  daemonInstanceId?: unknown;
  /** The host's clock when it said this. */
  now?: unknown;
  warnTokens?: unknown;
  agents?: unknown;
}

const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);

function read(raw: unknown, ahead: number): PromptCacheRecord | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const repliedAt = num(r.repliedAt);
  if (typeof r.agentId !== 'string' || !r.agentId || repliedAt === null || r.warns !== true) return null;
  if (r.state !== 'lapsing' && r.state !== 'lapsed') return null;
  const warmUntil = num(r.warmUntil);
  return {
    agentId: r.agentId, working: r.working === true, state: r.state,
    repliedAt: repliedAt + ahead, warmUntil: warmUntil === null ? null : warmUntil + ahead, contextTokens: num(r.contextTokens)
  };
}

export function createPromptCacheStore(clock: () => number = Date.now) {
  /** By daemon: each replaces its own list only. */
  const lists = new SvelteMap<string, ReadonlyMap<string, PromptCacheRecord>>();
  const daemonOf = new Map<string, string>();

  function apply(list: PromptCacheList): string | null {
    if (typeof list?.daemonInstanceId !== 'string' || !Array.isArray(list.agents)) return null;
    const ahead = clock() - (num(list.now) ?? clock());
    const records = list.agents.map((a) => read(a, ahead)).filter((a) => a !== null);
    // Last: an agent that a new daemon took over is as that one says.
    lists.delete(list.daemonInstanceId);
    lists.set(list.daemonInstanceId, new Map(records.map((r) => [r.agentId, r])));
    flushSync();
    return list.daemonInstanceId;
  }

  return {
    /** Reactive: what answering this agent costs, when that is worth saying. */
    of(agentId: string | null | undefined): PromptCacheRecord | undefined {
      if (!agentId) return undefined;
      let found: PromptCacheRecord | undefined;
      for (const list of lists.values()) found = list.get(agentId) ?? found;
      return found;
    },
    apply,
    /** A host's own answer: what a daemon that ran there before said is over. */
    listed(hostKey: string, list: PromptCacheList): void {
      const daemon = apply(list);
      if (!daemon) return;
      const before = daemonOf.get(hostKey);
      daemonOf.set(hostKey, daemon);
      if (before && before !== daemon) lists.delete(before);
      flushSync();
    },
    forgetHost(hostKey: string): void {
      const daemon = daemonOf.get(hostKey);
      if (daemon) lists.delete(daemon);
      daemonOf.delete(hostKey);
      flushSync();
    }
  };
}

export type PromptCacheStore = ReturnType<typeof createPromptCacheStore>;
