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
import { send, on } from '$lib/stores/messages';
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
  let unsubscribe: (() => void) | null = null;
  const requested = new Set<string>();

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
      send('ui:pref:get', { key: keyFor(provider) });
    }
    return byProvider.get(provider) ?? [];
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
    unsubscribe = on<{ key: string; value: string | null }>('ui:pref:value', (p) => {
      if (!p.key?.startsWith(KEY_PREFIX)) return;
      const provider = p.key.slice(KEY_PREFIX.length);
      if (!p.value) return;

      let parsed: unknown;
      try {
        parsed = JSON.parse(p.value);
      } catch {
        return; // A corrupt entry reads as "no history", never as a crash on startup.
      }
      if (!Array.isArray(parsed)) return;

      const entries = parsed
        .filter((e): e is ModelHistoryEntry =>
          !!e && typeof e === 'object' && typeof (e as ModelHistoryEntry).id === 'string')
        .slice(0, MAX_PER_PROVIDER);

      flushSync(() => {
        byProvider = new Map(byProvider).set(provider, entries);
      });
    });
  }

  function cleanup(): void {
    unsubscribe?.();
    unsubscribe = null;
    requested.clear();
    byProvider = new Map();
  }

  return { get, record, initialize, cleanup };
}

export const modelHistoryStore = createModelHistoryStore();
