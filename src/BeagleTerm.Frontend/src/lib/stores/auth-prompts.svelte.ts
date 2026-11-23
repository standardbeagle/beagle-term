/**
 * The questions the backend asks the user mid-connect: a credential (`auth:required` — an SSH
 * password, a key passphrase) and whether to replace a session server on a different build
 * (`auth:confirm-required`, held by serverReplacePromptStore), plus the backend giving up on the
 * latter (`auth:confirm-expired`).
 *
 * Moved out of App.svelte's onMount (`.claude/rules/god-objects`): the handlers are store state
 * written from the bus, and a component is the wrong owner for them — they could not be tested
 * without mounting the whole app, and the credential state lived in a component local.
 */
import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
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
}

function createAuthPromptStore() {
  let credential = $state<CredentialPrompt | null>(null);

  /** Subscribes the bus handlers. Returns the unsubscribes. */
  function subscribe(): (() => void)[] {
    return [
      // From the WebSocket, outside any Svelte event: mutate, then flush (flush-sync rule — the
      // wrapped form never runs its callback under vitest).
      on<CredentialPrompt>('auth:required', (payload) => {
        credential = {
          requestId: payload.requestId,
          prompt: payload.prompt,
          ...(payload.connectionKey != null ? { connectionKey: payload.connectionKey } : {}),
          ...(payload.hostLabel != null ? { hostLabel: payload.hostLabel } : {})
        };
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
        // A dialog that just vanishes is indistinguishable from one the user answered, so say
        // what happened and how to get the question back.
        const notice = serverReplacePromptStore.expiredNotice;
        if (notice) {
          notificationStore.showToast('Session server left running', notice, 'warning', {
            demand: 'Outcome',
            groupKey: 'server-replace-expired'
          });
          serverReplacePromptStore.clearExpiredNotice();
        }
      })
    ];
  }

  return {
    /** The credential the backend is waiting on, if any. */
    get credential() { return credential; },
    subscribe,
    respond(requestId: string, value: string) {
      send('auth:response', { requestId, credential: value });
      credential = null;
    },
    cancel(requestId: string) {
      send('auth:cancel', { requestId });
      credential = null;
    },
    /**
     * A credential or replace-the-server question asked of the previous page is still open on
     * the backend, and this page has no dialog for it until the backend asks again.
     */
    resync() {
      send('auth:resync', {});
    },
    reset() {
      credential = null;
    }
  };
}

export const authPromptStore = createAuthPromptStore();
