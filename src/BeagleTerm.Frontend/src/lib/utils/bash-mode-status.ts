/**
 * Whether the PsBash module loaded for one session — what the command input's bash toggle warns
 * about.
 *
 * A correlated request (`rpc.ts`), answered for the session it names. Every desktop mounts its own
 * command input and each asks about its own session; the reply used to be an id-less
 * `bashMode:status` broadcast that every input applied, so the last session to answer set (or
 * cleared) the "PsBash failed to load" warning on every tab.
 */
import { tryRequest } from '$lib/stores/rpc';

export interface BashModeStatus {
  loaded: boolean;
  error: string | null;
}

/**
 * The status of `sessionId` — answered by the session manager the tab's commands run on, on
 * whatever host that is — or null when it cannot be told: no reply, a dropped link, an unknown
 * session, or a session server too old to report it. Null is "unknown", never "failed": the caller
 * must not raise a load-failure warning on it.
 */
export async function queryBashModeStatus(
  sessionId: string,
  signal?: AbortSignal
): Promise<BashModeStatus | null> {
  const outcome = await tryRequest<{ loaded?: boolean; error?: string | null }>(
    'bashMode:status',
    { sessionId },
    // The result carries the module's load error AS DATA (`loaded: false, error: "..."`); reading
    // it as a failed request would turn "the module failed to load" into "cannot tell".
    { errorField: false, signal }
  );
  if (!outcome.ok) return null;
  return { loaded: outcome.value.loaded !== false, error: outcome.value.error ?? null };
}
