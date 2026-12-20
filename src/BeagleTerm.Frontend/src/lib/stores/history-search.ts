/**
 * One step of the command bar's history search, asked of the host that owns the session (`sm:history-search` →
 * daemon `sm.historySearch`). The daemon searches the session's own history — the list `!!` expands against and
 * `history` prints — with ps-bash's `HistorySearch`, so the bar and the ps-bash shell find the same entry for the same
 * keys. Nothing here decides a match.
 *
 * Never throws: a dropped transport or an older daemon that does not know the method mean the same thing to a key
 * press — nothing found.
 */
import { tryRequest } from '$lib/stores/rpc';

export interface HistoryMatch {
  /** The entry's index in the session's history (oldest first): where the next step goes on from. */
  index: number;
  command: string;
  /** Where the query begins in the command (0 for a prefix match). */
  matchStart: number;
}

export interface HistorySearchStep {
  /** `prefix`: Up/Down with text typed. `reverse`: Ctrl+R. */
  mode: 'prefix' | 'reverse';
  query: string;
  /** Index to search from (exclusive); omitted = the blank line past the newest entry. */
  from?: number;
  direction?: 'backward' | 'forward';
  /** The entry on the line now: a step never lands on the same text again. */
  shown?: string;
}

export async function searchHistory(
  sessionManagerId: string | undefined,
  step: HistorySearchStep,
  signal?: AbortSignal,
): Promise<HistoryMatch | null> {
  if (!sessionManagerId) return null;
  const outcome = await tryRequest<{ match?: HistoryMatch | null }>(
    'sm:history-search',
    { sessionManagerId, ...step },
    { signal, timeoutMs: 10_000 },
  );
  if (!outcome.ok) return null;
  const m = outcome.value?.match;
  return m && typeof m.command === 'string' && typeof m.index === 'number' ? m : null;
}
