/**
 * The "may I restart the session server that is currently serving?" question.
 *
 * The GUI backend asks it (`auth:confirm-required`) when a remote daemon's version hash does not
 * match the build we are about to deploy: replacing it ends every PTY session and agent chat that
 * daemon holds, so it is the user's call, not ours. The answer goes back over the credential
 * channel — `auth:response` with a yes/no credential, or `auth:cancel` for a dismissal — because
 * that path already carries the requestId correlation and the backend's pending map.
 *
 * Every non-answer keeps the old daemon on the backend (the prompter's human budget, then the
 * connect attaches to what is running), so a prompt that is never rendered costs the user an
 * upgrade, never their sessions. A timeout is NOT recorded as the user's "keep": the connection
 * reports `connection:olderServerAttached` and the tab offers Replace now (connectionStore).
 * That is also why a second question does not overwrite the first: it queues, and each one gets
 * an explicit answer instead of being silently dropped into a timeout.
 *
 * The queue is shown WHOLE, as one dialog (`pending`): a restart with several remote desktops asks
 * once per host at about the same moment, and one dialog per host in sequence gave no way to see
 * them together or to tell which desktops each one would end. Each request is still answered on its
 * own requestId — the backend asks per connection and keeps a pending entry per question.
 */

import { neverSent } from '$lib/stores/late-delivery';
import { send } from '$lib/stores/messages';

/**
 * Why we are asking. The two cases warrant different words: a version mismatch is an upgrade
 * decision, while an unrecognized health reply is "we cannot tell what is running there" — and
 * replacing on that basis ends sessions we could not even enumerate.
 *
 * `UnreachableRelay` is a third: the daemon's socket answers, so neither of the other two gates
 * fires, but nothing can be done with it — replacing it is a transport decision, not an upgrade.
 *
 * Optional: a host that does not send it gets the version-mismatch wording, which is what every
 * prompt meant before the field existed.
 */
export type ServerReplaceQuestion = 'VersionMismatch' | 'UnrecognizedHealth' | 'UnreachableRelay' | 'UpgradeImpact';

export interface ServerReplacePrompt {
  requestId: string;
  connectionKey: string;
  localVersion: string;
  remoteVersion: string;
  prompt: string;
  question: ServerReplaceQuestion;
  /**
   * How long the BACKEND will wait for this answer, in ms. The dialog counts down from this and
   * nothing else. It used to count down from the credential prompt's 180s, copied from the
   * password dialog, while the connect gave up at 60s — so from t=60s the dialog was still on
   * screen and still clickable, answering into a requestId that had already been dropped. The
   * click was a silent no-op and the user believed they had approved the replacement.
   */
  timeoutMs: number;
  /** The host's display label (B7), beside `connectionKey`. Absent from an older backend. */
  hostLabel?: string;
  /** When the backend stops waiting (ms since epoch), stamped on arrival. */
  deadline?: number;
  /**
   * `UpgradeImpact` only: what the upgrade would cut off, one line per kind, in the daemon's own account ("2 /claude
   * chats would restart with --resume"). An upgrade that would cut nothing off is never asked about.
   */
  impact?: string[];
  /** `UpgradeImpact` only: the recommended answer — `later` when what would be cut off is busy. */
  recommend?: 'later' | 'now';
  /** `UpgradeImpact` only: why it is not (or could not be) upgraded live; the question is then a restart. */
  detail?: string;
}

/**
 * The backend's budget when a host does not send one. It is the connect's figure, not the
 * credential dialog's: erring long is what produced the silent no-op above.
 */
const DEFAULT_TIMEOUT_MS = 60_000;

/** The credential values `CredentialPromptService.ConfirmReplaceAsync` reads as yes / no. */
export const REPLACE_ANSWER_YES = 'yes';
export const REPLACE_ANSWER_NO = 'no';
/**
 * "Replace when idle": attach to the running server now, and have its daemon replace it once no terminal on it is
 * working or waiting for input (`ServerReplacementAnswer.ReplaceWhenIdle`).
 */
export const REPLACE_ANSWER_WHEN_IDLE = 'when-idle';
/**
 * "Replace now": attach first, then the daemon warns every terminal, the window lists them with a countdown that can
 * still be cancelled, and it proceeds after its grace (`ServerReplacementAnswer.ReplaceAfterWarning`). The dialog never
 * sends a bare yes: a connect does not end a serving daemon's work unannounced.
 */
export const REPLACE_ANSWER_AFTER_WARNING = 'after-warning';

function normalize(payload: Partial<ServerReplacePrompt> | null | undefined): ServerReplacePrompt | null {
  if (!payload || typeof payload.requestId !== 'string' || payload.requestId === '') return null;
  return {
    requestId: payload.requestId,
    connectionKey: payload.connectionKey ?? '',
    localVersion: payload.localVersion ?? '',
    remoteVersion: payload.remoteVersion ?? '',
    prompt: payload.prompt ?? 'Replace the session server on this host?',
    question:
      payload.question === 'UnrecognizedHealth' || payload.question === 'UnreachableRelay' || payload.question === 'UpgradeImpact'
        ? payload.question
        : 'VersionMismatch',
    ...(Array.isArray(payload.impact)
      ? { impact: payload.impact.filter((l): l is string => typeof l === 'string' && l !== '').slice(0, 16) }
      : {}),
    ...(payload.recommend === 'later' || payload.recommend === 'now' ? { recommend: payload.recommend } : {}),
    ...(typeof payload.detail === 'string' && payload.detail !== '' ? { detail: payload.detail } : {}),
    timeoutMs:
      typeof payload.timeoutMs === 'number' && payload.timeoutMs > 0
        ? payload.timeoutMs
        : DEFAULT_TIMEOUT_MS,
    ...(typeof payload.hostLabel === 'string' && payload.hostLabel !== '' ? { hostLabel: payload.hostLabel } : {})
  };
}

function stamp(prompt: ServerReplacePrompt): ServerReplacePrompt {
  return { ...prompt, deadline: Date.now() + prompt.timeoutMs };
}

function createServerReplacePromptStore() {
  let queue = $state<ServerReplacePrompt[]>([]);
  let expiredNotice = $state<string | null>(null);
  /**
   * The dialog is up (spec v11 §3.6). Decide later and Esc put it off WITHOUT refusing: the
   * questions stay pending with their countdowns, the Inbox shows a card with Show dialog, and the
   * backend gives up on its own at the deadline. A question the user has not seen reopens it.
   */
  let dialogOpen = $state(true);

  /** Sends an answer. False when the page's link is down: nothing was sent, so the question stays. */
  function settled(type: 'auth:response' | 'auth:cancel', payload: { requestId: string; credential?: string }): boolean {
    return !neverSent(send(type, payload));
  }

  function answer(credential: string) {
    const current = queue[0];
    if (!current) return;
    if (!settled('auth:response', { requestId: current.requestId, credential })) return;
    queue = queue.slice(1);
  }

  return {
    /** The question on screen, or null when there is none. */
    get current(): ServerReplacePrompt | null {
      return queue[0] ?? null;
    },

    /** Questions asked but not yet shown — one dialog at a time, nothing dropped. */
    get pendingCount(): number {
      return queue.length;
    },

    /** Records an `auth:confirm-required`. A payload without a requestId is unanswerable; drop it. */
    request(payload: Partial<ServerReplacePrompt> | null | undefined): void {
      const prompt = normalize(payload);
      if (!prompt) return;
      if (queue.some((p) => p.requestId === prompt.requestId)) return;
      queue = [...queue, stamp(prompt)];
      // A new question is one the user has not seen: it brings the dialog back.
      dialogOpen = true;
    },

    /** The dialog is up; false after Decide later / Esc until Show dialog or a new question. */
    get dialogOpen(): boolean {
      return dialogOpen;
    },

    /** Decide later / Esc: the dialog goes, nothing is refused, every countdown keeps running. */
    putOff(): void {
      dialogOpen = false;
    },

    /** Show dialog, from the Inbox card or the pulse. */
    showDialog(): void {
      if (queue.length > 0) dialogOpen = true;
    },

    /** Every question asked and not yet answered, oldest first — the dialog shows them all. */
    get pending(): readonly ServerReplacePrompt[] {
      return queue;
    },

    /** Answers one question, wherever it is in the queue. Unknown ids (already expired) are ignored. */
    answerOne(requestId: string, credential: string): void {
      if (!queue.some((p) => p.requestId === requestId)) return;
      if (!settled('auth:response', { requestId, credential })) return;
      queue = queue.filter((p) => p.requestId !== requestId);
    },

    /** The same answer to every pending question. */
    answerAll(credential: string): void {
      queue = queue.filter((p) => !settled('auth:response', { requestId: p.requestId, credential }));
    },

    /** One question taken away unanswered (its own countdown ran out). A cancel is a refusal. */
    dismissOne(requestId: string): void {
      if (!queue.some((p) => p.requestId === requestId)) return;
      if (!settled('auth:cancel', { requestId })) return;
      queue = queue.filter((p) => p.requestId !== requestId);
    },

    /** The dialog dismissed (Escape): every pending question cancelled. */
    dismissAll(): void {
      queue = queue.filter((p) => !settled('auth:cancel', { requestId: p.requestId }));
    },

    /** Approve: restart the remote daemon, ending the sessions it holds. */
    replace(): void {
      answer(REPLACE_ANSWER_YES);
    },

    /** Refuse: keep the running daemon and its sessions, at the cost of an older build. */
    keep(): void {
      answer(REPLACE_ANSWER_NO);
    },

    /** Dismissed without choosing. The backend treats a cancel as a refusal. */
    dismiss(): void {
      const current = queue[0];
      if (!current) return;
      if (!settled('auth:cancel', { requestId: current.requestId })) return;
      queue = queue.slice(1);
    },

    /**
     * The backend gave up on a question (`auth:confirm-expired`) — it timed out, or the connect
     * that asked was cancelled. Take the dialog away and say why.
     *
     * The requestId is matched anywhere in the queue, not just at the head: a queued question can
     * expire while an earlier one is still on screen, and leaving it there would put a dialog up
     * whose buttons answer into a request nobody is listening for. Which is the whole defect —
     * a click that silently does nothing while the user believes they approved a replacement.
     */
    expire(payload: { requestId?: string; connectionKey?: string } | null | undefined): void {
      const requestId = payload?.requestId;
      if (typeof requestId !== 'string' || requestId === '') return;
      const victim = queue.find((p) => p.requestId === requestId);
      if (!victim) return;
      queue = queue.filter((p) => p.requestId !== requestId);
      const host = payload?.connectionKey || victim.connectionKey;
      // Nobody answered, which is not a "keep": the tab says it is on an older server and offers
      // Replace now (connection:olderServerAttached).
      expiredNotice = host
        ? `Nobody answered in time, so ${host} kept its running (older) server; use Replace now on its tab, or reconnect to be asked again.`
        : 'Nobody answered in time, so the running (older) server was kept; use Replace now on its tab, or reconnect to be asked again.';
    },

    /** Why the dialog vanished, or null. Cleared once the user has seen it. */
    get expiredNotice(): string | null {
      return expiredNotice;
    },

    clearExpiredNotice(): void {
      expiredNotice = null;
    },

    /** Drop everything without answering — used by tests and on teardown. */
    reset(): void {
      queue = [];
      expiredNotice = null;
      dialogOpen = true;
    }
  };
}

export const serverReplacePromptStore = createServerReplacePromptStore();
