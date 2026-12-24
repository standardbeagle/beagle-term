/**
 * Closing an agent chat is a request with an answer, and the desktop's record of the chat is
 * forgotten only on a confirmed close.
 *
 * The chats used to send `*:close` and `desktop:forgetAttachment` back to back. A close that did
 * not happen — the bridge dropped, the agent would not stop, the transcript delete was rejected —
 * left the host holding a running agent (it keeps a failed close for retry, by design) while the
 * desktop had already forgotten it: nothing listed it, nothing could reach it, and it kept the
 * daemon alive. Keeping the record on failure means a reload brings the chat back, where it can be
 * closed again; "could not close" must never be recorded as "closed".
 *
 * Every close here is BOUNDED (a deadline on silence, and the link dropping) and the overlay is
 * already gone by the time it runs, so a host that never answers cannot hang the UI — it ends in
 * the toast below instead.
 *
 * Outlives the component that calls it, on purpose: it runs from a teardown.
 */
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { processStore } from '$lib/stores/process.svelte';

export type AgentCloseMethod = 'acp:close';

type Attempt = Promise<{ ok: true } | { ok: false; message: string }>;

/**
 * Runs one close and settles the desktop record on its answer: forgotten when confirmed, kept —
 * and the user told, with a way back — when not.
 */
async function confirmClose(recordId: string, what: string, attempt: Attempt, shown = 'chat'): Promise<boolean> {
  const outcome = await attempt;
  if (outcome.ok) {
    send('desktop:forgetAttachment', { id: recordId });
    return true;
  }
  notificationStore.showToast(
    `Could not close the ${what}`,
    `${outcome.message} It may still be running; reload to bring the ${shown} back and close it again.`,
    'error'
  );
  return false;
}

/** Closes one agent session on its host. Resolves true when the host confirmed it. */
export async function closeAgentSession(method: AgentCloseMethod, sessionId: string): Promise<boolean> {
  return confirmClose(sessionId, 'agent',
    tryRequest(method, { sessionId }).then((o) => (o.ok ? { ok: true as const } : { ok: false as const, message: o.error.message })));
}

/**
 * A chat was closed while its create/spawn was in flight, and that request then went silent —
 * neither created nor refused. An agent may have started on its host that nothing will stop, and
 * nothing records it yet, so it would leak SILENTLY. Say so; the user can check the host.
 */
export function reportUnconfirmedStartClose(what: string): void {
  notificationStore.showToast(
    `Could not confirm ${what} was stopped`,
    `The chat was closed while ${what} was starting, and its host never answered. ` +
      'It may have started anyway and still be running on that host.',
    'warning'
  );
}

/** Silence budget for a transcript delete — the daemon may be busy archiving the file. */
const TRANSCRIPT_FORGET_SILENCE_MS = 20_000;

/**
 * Closes a `/claude` chat, whose agent is a pipes PROCESS rather than a journaled session.
 *
 * - A live chat: the CLI is killed, and only a confirmed kill (`process:killed`, or its exit)
 *   forgets the record. It used to fire `process:kill` and forget the record in the same breath,
 *   so a kill that never landed left a running CLI nothing pointed at.
 * - A recovered chat (`recovered: true`): there is no process, only the dead process's persisted
 *   stream, and closing is what discards it — `process:transcript {forget}`, then the record.
 *   Also how a restart retires the recovered chat it replaced.
 */
export async function closeClaudeProcess(
  processId: string,
  sessionManagerId: string | undefined,
  opts: { recovered?: boolean } = {}
): Promise<boolean> {
  const attempt: Attempt = opts.recovered
    ? tryRequest('process:transcript', { processId, sessionManagerId, forget: true },
        { timeoutMs: TRANSCRIPT_FORGET_SILENCE_MS })
        .then((o) => (o.ok ? { ok: true as const } : { ok: false as const, message: o.error.message }))
    : processStore.killProcess(processId, { sessionManagerId })
        .then((o) => (o.ok ? { ok: true as const } : { ok: false as const, message: o.message }));
  return confirmClose(processId, 'Claude chat', attempt);
}

/**
 * Ends the terminal of a block the user closed or dismissed. Its host can refuse or never answer (its link is down while
 * this page's is up): the terminal then runs on, and its record is what brings it back.
 *
 * `reported`: the caller also ends the session it runs in, which says itself what it could not end.
 */
export async function closeInlineTerminal(
  processId: string,
  sessionManagerId: string | undefined,
  opts: { reported?: boolean } = {}
): Promise<boolean> {
  const attempt = processStore.killProcess(processId, { sessionManagerId });
  if (!opts.reported) return confirmClose(processId, 'terminal', attempt, 'terminal');
  const { ok } = await attempt;
  if (ok) send('desktop:forgetAttachment', { id: processId });
  return ok;
}
