/**
 * Threads the session daemon stopped because they were finished (docs/design/chat-threads.md §4.3), as it tells them.
 *
 * The daemon owns the state; this is the window's copy, kept outside the chat's component because a chat can come to
 * rest, or start again, while its desktop is not shown. A chat at rest has no process, but it is not over: its next
 * message goes into its queue, and the daemon starts it again to send it.
 */
import { SvelteMap } from 'svelte/reactivity';
import { on } from '$lib/stores/messages';
import { processStore } from '$lib/stores/process.svelte';
import { agentTurns } from '$lib/stores/agent-turns.svelte';

export type ClaudeRestState = 'stopping' | 'resting' | 'waking';

export interface ClaudeRest {
  state: ClaudeRestState;
  /** Why it could not be started again, when the last try failed. */
  error: string | null;
}

const STATES: ReadonlySet<string> = new Set(['stopping', 'resting', 'waking']);

/** The rest from its wire shape; null when none (an older daemon, or the chat is not at rest). */
export function parseRest(raw: unknown): ClaudeRest | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.state !== 'string' || !STATES.has(r.state)) return null;
  return { state: r.state as ClaudeRestState, error: typeof r.error === 'string' && r.error ? r.error : null };
}

export interface RestPayload { processId?: string; state?: string; held?: boolean; rest?: unknown }

function createClaudeRests() {
  const rests = new SvelteMap<string, ClaudeRest>();
  /** Started again without this window reading it: a chat showing it must attach. */
  const unread = new Set<string>();

  function set(processId: string, raw: unknown): ClaudeRest | null {
    const rest = parseRest(raw);
    if (rest) rests.set(processId, rest);
    else rests.delete(processId);
    return rest;
  }

  function forget(processId: string): void {
    rests.delete(processId);
    unread.delete(processId);
  }

  on<RestPayload>('process:rest', (payload) => {
    const id = payload.processId;
    if (!id) return;
    set(id, payload.rest);
    if (payload.state !== 'started') {
      if (payload.state !== 'awake') unread.delete(id);
      return;
    }
    // A new process under the same id: its output and its turns count from the start again.
    agentTurns.invalidate(id);
    processStore.startedAgain(id);
    if (payload.held === true) unread.delete(id);
    else unread.add(id);
  });

  // The daemon that kept them is gone: an ordinary interrupted chat.
  on<{ processIds?: string[]; reason?: string }>('process:interrupted', (payload) => {
    if (payload.reason === 'daemon-restarted') for (const id of payload.processIds ?? []) forget(id);
  });

  return {
    of: (processId: string | null | undefined): ClaudeRest | null => (processId ? rests.get(processId) ?? null : null),
    /** What an attach or a transcript read said. */
    set,
    forget,
    /** True once when the chat was started again and this window does not read it yet. */
    takeUnread: (processId: string): boolean => unread.delete(processId)
  };
}

export const claudeRests = createClaudeRests();
