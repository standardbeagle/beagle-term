/**
 * The questions the backend asks the user mid-connect: a credential (`auth:required` — an SSH
 * password, a key passphrase; `auth:expired` when the backend stops waiting for one) and whether to replace a session server on a different build
 * (`auth:confirm-required`, held by serverReplacePromptStore), plus the backend giving up on the
 * latter (`auth:confirm-expired`).
 *
 * Moved out of App.svelte's onMount (`.claude/rules/god-objects`): the handlers are store state
 * written from the bus, and a component is the wrong owner for them — they could not be tested
 * without mounting the whole app, and the credential state lived in a component local.
 */
import { neverSent } from '$lib/stores/late-delivery';
import { flushSync } from 'svelte';
import { on, onConnectionChange, send } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { serverReplacePromptStore, type ServerReplacePrompt } from '$lib/stores/server-replace-prompt.svelte';

export interface CredentialPrompt {
  requestId: string;
  prompt: string;
  /**
   * The host asking (B7): its connection key, as the rail keys hosts, and its display label.
   * Absent from an older backend; the key is null for a raw `ssh://` PTY, which has no session
   * server and so no connection key.
   */
  connectionKey?: string | null;
  hostLabel?: string | null;
  /**
   * The backend can keep this answer: an SSH login password, saved in BeagleTerm's secrets only
   * if the person ticks "Remember this password" (off for every question) and the login works.
   */
  offerRemember?: boolean;
}

function createAuthPromptStore() {
  /**
   * Every credential asked and not yet answered, oldest first (B7, spec v11 §3.6). The dialog shows
   * the head; each queued request has a status card in the Inbox; answering advances to the next.
   * A second `auth:required` used to overwrite the first, which left its connect waiting on an
   * answer nobody could give.
   */
  let queue = $state<CredentialPrompt[]>([]);

  /** Cancelled while the page's link was down. The backend still waits for these: it is told once the link is back. */
  const untold = new Set<string>();

  function tellCancel(requestId: string) {
    if (neverSent(send('auth:cancel', { requestId }))) untold.add(requestId);
    else untold.delete(requestId);
  }

  function remove(requestId: string) {
    queue = queue.filter((c) => c.requestId !== requestId);
  }

  /** Subscribes the bus handlers. Returns the unsubscribes. */
  function subscribe(): (() => void)[] {
    return [
      onConnectionChange(({ status }) => {
        if (status === 'connected') for (const id of [...untold]) tellCancel(id);
      }),
      // From the WebSocket, outside any Svelte event: mutate, then flush (flush-sync rule — the
      // wrapped form never runs its callback under vitest).
      on<CredentialPrompt>('auth:required', (payload) => {
        if (typeof payload.requestId !== 'string' || payload.requestId === '') return;
        // Asked again (a resync) after the user cancelled it: that is the answer.
        if (untold.has(payload.requestId)) return tellCancel(payload.requestId);
        const next: CredentialPrompt = {
          requestId: payload.requestId,
          prompt: payload.prompt,
          ...(payload.connectionKey != null ? { connectionKey: payload.connectionKey } : {}),
          ...(payload.hostLabel != null ? { hostLabel: payload.hostLabel } : {}),
          ...(payload.offerRemember === true ? { offerRemember: true } : {})
        };
        // The same request asked again (a resync) replaces its entry in place.
        queue = queue.some((c) => c.requestId === next.requestId)
          ? queue.map((c) => (c.requestId === next.requestId ? next : c))
          : [...queue, next];
        flushSync();
      }),
      // The backend stopped waiting for a credential (the connect's budget fired, or it was
      // cancelled). Take its dialog down: left up, it would keep a typed secret on screen for a
      // request nothing is listening for, ahead of the next host's question.
      on<{ requestId?: string }>('auth:expired', (payload) => {
        if (typeof payload?.requestId !== 'string') return;
        untold.delete(payload.requestId);
        remove(payload.requestId);
        flushSync();
      }),
      // A remote daemon on a different build is currently serving; replacing it ends its
      // sessions, so the user decides. Unanswered is a refusal on the backend after 60s.
      on<Partial<ServerReplacePrompt>>('auth:confirm-required', (payload) => {
        serverReplacePromptStore.request(payload);
        flushSync();
      }),
      // The backend gave up on that question and dropped its requestId. Take the dialog down:
      // left up, its buttons answer into a request nobody is listening for, so the click is a
      // silent no-op while the user believes they approved the replacement.
      on<{ requestId?: string; connectionKey?: string }>('auth:confirm-expired', (payload) => {
        serverReplacePromptStore.expire(payload);
        flushSync();
        // A dialog that just vanishes is indistinguishable from one the user answered, so the
        // history says what happened. Only the history: the host is now on an older server, which
        // the window's header line already shows with Replace (connection:olderServerAttached), so
        // a toast and a drawer row per expiry repeated the bar's own question — five "Session server
        // left running" rows for one host. One entry per host, counted when it happens again.
        const notice = serverReplacePromptStore.expiredNotice;
        if (notice) {
          notificationStore.record('Session server left running', notice, {
            severity: 'warning',
            demand: 'Ambient',
            scope: 'host',
            dedupeKey: `server-replace-expired:${payload?.connectionKey || notice}`
          });
          serverReplacePromptStore.clearExpiredNotice();
        }
      })
    ];
  }

  return {
    /** The credential the dialog shows: the oldest the backend is waiting on, if any. */
    get credential(): CredentialPrompt | null { return queue[0] ?? null; },
    /** Every credential the backend is waiting on, oldest first. */
    get credentials(): readonly CredentialPrompt[] { return queue; },
    subscribe,
    /**
     * Answers ONE request, by the id its dialog was opened for. The secret goes straight onto the
     * wire and is never kept here: this store holds questions, not answers. False when it was not sent and the
     * question is still open.
     */
    respond(requestId: string, value: string, remember = false): boolean {
      const asked = queue.find((c) => c.requestId === requestId);
      if (!asked) return true;
      // "Remember" is only ever sent for a question that offered it.
      // Not sent (the page's link is down): the question stays, or the user could not answer it again.
      if (neverSent(send('auth:response', { requestId, credential: value, ...(remember && asked.offerRemember ? { remember: true } : {}) }))) return false;
      remove(requestId);
      return true;
    },
    /** The question goes at once, link or no link: a modal the user cannot leave would hold the whole window. */
    cancel(requestId: string) {
      remove(requestId);
      tellCancel(requestId);
    },
    /**
     * The backend's own wait is over, so the question goes even if it cannot be told: its `auth:expired` was missed if
     * the link was down when it was sent.
     */
    timedOut(requestId: string) {
      send('auth:cancel', { requestId });
      remove(requestId);
    },
    /**
     * A credential or replace-the-server question asked of the previous page is still open on
     * the backend, and this page has no dialog for it until the backend asks again.
     */
    resync() {
      send('auth:resync', {});
    },
    reset() {
      queue = [];
      untold.clear();
    }
  };
}

export const authPromptStore = createAuthPromptStore();
