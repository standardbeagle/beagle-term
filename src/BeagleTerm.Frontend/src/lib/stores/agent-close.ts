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
 * Outlives the component that calls it, on purpose: it runs from a teardown.
 */
import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';

export type AgentCloseMethod = 'acp:close' | 'copilot:close';

/** Closes one agent session on its host. Resolves true when the host confirmed it. */
export async function closeAgentSession(method: AgentCloseMethod, sessionId: string): Promise<boolean> {
  const outcome = await tryRequest(method, { sessionId });
  if (outcome.ok) {
    send('desktop:forgetAttachment', { id: sessionId });
    return true;
  }
  notificationStore.showToast(
    'Could not close the agent',
    `${outcome.error.message} It may still be running; reload to bring the chat back and close it again.`,
    'error'
  );
  return false;
}
