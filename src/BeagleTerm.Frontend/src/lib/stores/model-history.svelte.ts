/**
 * Which models you have actually used, per agent provider, most recent first.
 *
 * Every provider offers a long list — Copilot's model catalogue, an ACP agent's model/mode/effort
 * options — and a user works with two or three of them. Without a memory the picker reopens as an
 * undifferentiated list every time, so choosing a model is a search rather than a recall, and a
 * model chosen once has to be found again from scratch.
 *
 * Persisted through the `ui:pref:*` channel (SessionStore on the backend), so it survives a
 * reload, a restart, and a machine that went to sleep with a chat open — the case where an
 * in-memory list is exactly as useless as no list.
 *
 * Keyed by PROVIDER, not by session: "the models I use with Copilot" is a fact about the user,
 * and a fresh chat is precisely when a suggestion is most useful. The selection ITSELF still
 * belongs to its session — this store never decides what a session is running, only what to
 * offer first.
 */
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { flushSync } from 'svelte';

/** How many entries a provider remembers. Long enough to cover a rotation, short enough to scan. */
const MAX_PER_PROVIDER = 8;

const KEY_PREFIX = 'model.history::';

/** Providers that have a model selector. `acp:<agent>` keeps agents apart — they share no catalogue. */
export type ModelProvider = string;

export interface ModelHistoryEntry {
  /** The model id as the provider names it — what gets sent back when re-selected. */
  id: string;
  /** Display name at the time it was chosen, so a remembered entry is still readable offline. */
  name?: string;
  /** Wall-clock ms of the most recent selection. */
  usedAt: number;
}

function createModelHistoryStore() {
  let byProvider = $state<Map<string, ModelHistoryEntry[]>>(new Map());
  /** Providers whose load is in flight or done. A failed load leaves, so the next `get` retries. */
  const requested = new Set<string>();
  /** Aborts every in-flight load on cleanup, so a late reply cannot land in a reset store. */
  let lifetime = new AbortController();

  function keyFor(provider: string): string {
    return KEY_PREFIX + provider;
  }

  /** Most-recent-first history for a provider. Empty until its stored value arrives. */
  function get(provider: string | undefined | null): ModelHistoryEntry[] {
    if (!provider) return [];
    // Lazily ask for a provider the first time anything renders it, rather than enumerating
    // providers up front: an ACP agent's key is only known once that agent is running.
    if (!requested.has(provider)) {
      requested.add(provider);
      void load(provider, lifetime.signal);
    }
    return byProvider.get(provider) ?? [];
  }

  /**
   * One correlated read of a provider's history. A lost or failed reply settles on the rpc.ts
   * silence deadline and un-marks the provider, so the next `get` asks again — it used to stay
   * "requested" forever, and the picker never offered that provider's history for the session.
   * Nothing reactive changes on failure, so the retry waits for a real next use rather than
   * looping.
   */
  async function load(provider: string, signal: AbortSignal): Promise<void> {
    const outcome = await tryRequest<{ key: string; value: string | null }>(
      'ui:pref:get',
      { key: keyFor(provider) },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    if (signal.aborted) return;
    if (!outcome.ok) {
      requested.delete(provider);
      return;
    }
    const entries = parseEntries(outcome.value.value);
    if (!entries) return;
    byProvider = new Map(byProvider).set(provider, entries);
    flushSync();
  }

  /** A stored history, or null for absent/corrupt — which reads as "no history", never a crash. */
  function parseEntries(value: string | null | undefined): ModelHistoryEntry[] | null {
    if (!value) return null;
    let parsed: unknown;
    try {
      parsed = JSON.parse(value);
    } catch {
      return null;
    }
    if (!Array.isArray(parsed)) return null;
    return parsed
      .filter((e): e is ModelHistoryEntry =>
        !!e && typeof e === 'object' && typeof (e as ModelHistoryEntry).id === 'string')
      .slice(0, MAX_PER_PROVIDER);
  }

  /**
   * Records a selection. Re-selecting a remembered model moves it to the front rather than
   * duplicating it — the list answers "what do I use", and an entry appearing twice would say
   * the opposite of what its position means.
   */
  function record(
    provider: string | undefined | null,
    id: string,
    name?: string | null
  ): void {
    if (!provider || !id) return;

    const existing = byProvider.get(provider) ?? [];
    const next: ModelHistoryEntry[] = [
      { id, name: name ?? existing.find((e) => e.id === id)?.name ?? undefined, usedAt: Date.now() },
      ...existing.filter((e) => e.id !== id)
    ].slice(0, MAX_PER_PROVIDER);

    flushSync(() => {
      byProvider = new Map(byProvider).set(provider, next);
    });
    send('ui:pref:set', { key: keyFor(provider), value: JSON.stringify(next) });
  }

  function initialize(): void {
    cleanup();
  }

  function cleanup(): void {
    lifetime.abort();
    lifetime = new AbortController();
    requested.clear();
    byProvider = new Map();
  }

  return { get, record, initialize, cleanup };
}

export const modelHistoryStore = createModelHistoryStore();
