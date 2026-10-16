/**
 * The start-and-end lifecycle of one agent chat — `/acp`, `/copilot`, `/claude` — as ONE state
 * machine with a per-protocol adapter.
 *
 * Each chat used to hand-roll the same machine, and the copies drifted: which correlation id a
 * `*:created` must carry to bind, when a silent create or attach becomes a stated failure with a
 * Retry (and under which id the retry goes), what a refused attach means (gone, held by another
 * window, or merely unverified), and what a CLOSE must still end — the bound session, an attach
 * still in flight, or a create nobody will answer to now (`closeWhenCreated` / `killWhenSpawned`).
 * The adapter supplies only what differs: the messages and payloads of the protocol.
 *
 *   idle ──create()──▶ creating ──bind(id)──▶ bound
 *     │                  │  └─silence─▶ failed (Retry: a FRESH id, then create() again)
 *     └──attach(id)──▶ attaching ──bind(id)──▶ bound
 *                        ├─refuseAttach: gone (record forgotten) │ held (Take over) │ unverified (Retry)
 *                        └─silence─▶ failed (Retry: a FRESH id, then attach() again)
 *
 * A start binds ONLY on an answer carrying the correlation id of the attempt now in flight
 * (`bind`). A retry goes out under a new id, so the abandoned attempt's late answer — the daemon
 * serialises attaches, so its whole replay still arrives — is ignored instead of binding the chat
 * and doubling every token. That holds for a host that answers each retried attach with a
 * created of its own, as well as for one that answers only the first.
 *
 * A start in flight is remembered on the chat's session (`pendingStart`), not only here: a chat
 * remounted while its create is out (a desktop switch is enough) used to send the create AGAIN,
 * and the host started a second agent nothing would ever close. The remount resumes the pending
 * start instead (`resumePending`).
 *
 * And the ANSWER to that start may arrive while no chat is mounted to hear it — a tab or desktop
 * switch in the second a spawn takes. The handler that would have bound it went with the
 * component, and the remount then waited for an answer that had already gone past: the agent ran
 * on its host, never recorded on the desktop and never bound, and the remount's silence offered a
 * Retry that started a second one. An adapter that can record a binding without its component
 * (`recordUnmountedBinding`) has the answer kept for it instead: an incidental unmount with a
 * create out hands that create to a store-level watcher (`holdCreateForRemount`), which records
 * the desktop linkage the moment it is answered — owned by the chat slot, so a reload restores it
 * even if the chat is never shown again — and leaves the answer on the slot (`answered`), where
 * the remount takes it (`takeAnswered`) and binds.
 *
 * Closing is the user's act and the only one that ends anything (`teardown(true)`); an incidental
 * unmount (`teardown(false)`) detaches and leaves the agent running — the tmux model.
 * `.claude/rules/cleanup-on-destroy`: the teardown reads plain fields only, never `$state`.
 */
import {
  createAttemptHolder, startPendingAttempt, provesSessionGone, heldElsewhereHolder, takeoverOffer
} from './agent-attempt';
import { reportUnconfirmedStartClose } from './agent-close';
import { interruptions } from './interruptions.svelte';

/**
 * A start this chat sent and has not yet BOUND. Kept on the chat's session across remounts.
 * `answered`: a create whose answer arrived while no chat was mounted — the session exists and its
 * desktop record is written; the next mount binds it (`takeAnswered`).
 */
export type PendingStart =
  | { kind: 'create'; correlationId: string }
  | { kind: 'attach'; correlationId: string; sessionId: string }
  | { kind: 'answered'; correlationId: string; sessionId: string };

/**
 * Creates handed to the store while their chat is unmounted, by correlation id → disposer. Module
 * scope on purpose: this is the part of a start that must outlive the component that sent it.
 * A remount that takes the start back over cancels its entry.
 */
const unmountedCreates = new Map<string, () => void>();

function releaseUnmountedCreate(correlationId: string | undefined) {
  if (!correlationId) return;
  const dispose = unmountedCreates.get(correlationId);
  if (!dispose) return;
  unmountedCreates.delete(correlationId);
  dispose();
}

/** What a chat shows when its start failed, and how to try again. */
export interface StartFailure {
  message: string;
  onRetry: () => void;
  actionLabel?: string;
}

export interface AgentChatAdapter {
  /** Who is being started, for the report when a closed chat's create is never answered. */
  label: string;
  /** What the interruption names when an attach could not be verified (`/acp agent chat`). */
  what: string;
  /** The session manager the chat runs on, for that interruption. */
  sessionManagerId?: string;
  createSilenceMs: number;
  attachSilenceMs: number;
  /** Sends the create (or spawn). Returns the correlation id it went out under. */
  sendCreate(): string;
  /**
   * Sends the attach to an existing session. `takeover` names the holder to displace — only ever
   * the one a refusal named, after the user chose to. Returns the correlation id it went out under.
   */
  sendAttach(sessionId: string, takeover?: string): string;
  /** The user's close of a session this chat owns. Forgets its record once confirmed. */
  close(sessionId: string): void;
  /** Closes the recovered chat this one replaced. Defaults to `close`. */
  closeSuperseded?(sessionId: string): void;
  /** Forgets the desktop record of a session the host PROVED gone. */
  forgetRecord(sessionId: string): void;
  /**
   * Watches the answer to an ABANDONED create, matched on its correlation id alone: `created` when
   * it turned into a session after all, `refused` when the host refused it. Returns the unsubscribe.
   */
  watchCreate(correlationId: string, outcome: { created(sessionId: string): void; refused(): void }): () => void;
  /**
   * Records, without the component, what binding a session to this chat records — the desktop
   * linkage a reload restores from, owned by the chat slot's `ownerProcessId`. Called when this
   * chat's create is answered while it is unmounted. Optional: an adapter without it keeps the
   * old behaviour (the remount waits for the answer itself).
   */
  recordUnmountedBinding?(sessionId: string): void;
}

export interface AgentChatLifecycleHooks {
  /** The start went silent, or the link dropped. `retry` starts it again under a fresh id. */
  onSilent(kind: 'create' | 'attach', retry: () => void): void;
  /** Mints a fresh id on the chat's session before a retry, when the protocol sends under it. */
  renewCorrelationId?(): void;
}

export interface AgentChatSessionSlot {
  /** See {@link PendingStart}. A plain field — read from a teardown. */
  pendingStart: PendingStart | null;
}

export function createAgentChatLifecycle(
  adapter: AgentChatAdapter,
  hooks: AgentChatLifecycleHooks,
  slot: AgentChatSessionSlot
) {
  const attempts = createAttemptHolder();

  /** The correlation id of the attempt now in flight — the only one a `*:created` may bind on. */
  let currentCorrelationId: string | null = null;
  /** A create sent and not answered (created, refused, failed). */
  let pendingCreateId: string | null = null;
  /** The session an attach named, from the send until it binds or is refused. */
  let attachingSessionId: string | null = null;
  /** The session this chat is bound to, kept outside the session store (whose close clears it). */
  let boundSessionId: string | null = null;
  /** True from an attach until the host says the replay is over: replayed events are history. */
  let replaying = false;
  /** The user took a recovered chat's restart: closing it must keep its transcript and record. */
  let restartRequested = false;
  /** The recovered chat this one replaced, until this one's own session exists. */
  let supersededSessionId: string | null = null;
  /** The session is PROVEN gone and its record already forgotten: a close has nothing to end. */
  let gone = false;

  function settle() {
    attempts.settle();
  }

  /**
   * Budgets one start's silence. On silence the attempt is NOT forgotten: an answer that is merely
   * late still binds (and clears the failure), and a close still ends what it turns into. Only a
   * Retry supersedes it — under a fresh id, so its late answer can no longer bind, and an abandoned
   * create is watched so the agent it may still turn into is closed rather than left running.
   */
  function arm(kind: 'create' | 'attach', correlationId: string, resend: () => void) {
    attempts.begin({
      correlationId,
      timeoutMs: kind === 'create' ? adapter.createSilenceMs : adapter.attachSilenceMs,
      onSilence: () => {
        settle();
        if (kind === 'attach') replaying = false;
        hooks.onSilent(kind, () => {
          const abandoned = kind === 'create' ? pendingCreateId : null;
          hooks.renewCorrelationId?.();
          resend();
          if (abandoned && abandoned !== pendingCreateId) closeWhenCreated(abandoned, { report: false });
        });
      }
    });
  }

  function create() {
    attachingSessionId = null;
    const correlationId = adapter.sendCreate();
    currentCorrelationId = correlationId;
    pendingCreateId = correlationId;
    slot.pendingStart = { kind: 'create', correlationId };
    arm('create', correlationId, create);
  }

  function attach(sessionId: string, takeover?: string) {
    replaying = true;
    attachingSessionId = sessionId;
    const correlationId = adapter.sendAttach(sessionId, takeover);
    currentCorrelationId = correlationId;
    slot.pendingStart = { kind: 'attach', correlationId, sessionId };
    arm('attach', correlationId, () => attach(sessionId));
  }

  /**
   * A remount while a start this chat sent is still unanswered: re-arm its deadline and wait for
   * ITS answer instead of sending it again. True when there was one.
   */
  function resumePending(): boolean {
    const pending = slot.pendingStart;
    // An answered create is not resumed — it is bound (`takeAnswered`), which the chat must ask
    // for first: waiting on it here would wait for an answer that has already arrived.
    if (!pending || pending.kind === 'answered') return false;
    // This mount takes the start back over from the store.
    releaseUnmountedCreate(pending.correlationId);
    currentCorrelationId = pending.correlationId;
    if (pending.kind === 'create') {
      pendingCreateId = pending.correlationId;
      arm('create', pending.correlationId, create);
    } else {
      replaying = true;
      attachingSessionId = pending.sessionId;
      const sessionId = pending.sessionId;
      arm('attach', pending.correlationId, () => attach(sessionId));
    }
    return true;
  }

  /**
   * A create of this chat's that was answered while no chat was mounted (see the module note):
   * binds it, exactly as `bind` would have, and returns the session id for the chat to finish
   * binding with — or null when there is none. Ask before `resumePending`.
   */
  function takeAnswered(): string | null {
    const pending = slot.pendingStart;
    if (pending?.kind !== 'answered') return null;
    currentCorrelationId = pending.correlationId;
    return bind(pending.correlationId, pending.sessionId) ? pending.sessionId : null;
  }

  /**
   * Hands an unanswered create to the store for the time no chat is mounted. Its answer is then
   * recorded on the slot (`answered`) and on the desktop (`recordUnmountedBinding`) — or, if the
   * chat was closed or reopened for something else meanwhile (the slot no longer names this
   * create), the session it turned into is closed, since nothing will ever bind it. A refusal
   * leaves the slot as it is: nothing was started, and the remount reports the start as failed.
   * Released when a remount takes the start back, the answer arrives, the start goes silent, or
   * the link drops — the same bounds as {@link closeWhenCreated}.
   */
  function holdCreateForRemount(correlationId: string) {
    const record = adapter.recordUnmountedBinding?.bind(adapter);
    if (!record) return;
    releaseUnmountedCreate(correlationId);
    const ownsSlot = () => slot.pendingStart?.kind === 'create' && slot.pendingStart.correlationId === correlationId;
    const release = () => releaseUnmountedCreate(correlationId);
    let unwatch = () => {};
    let disposeDeadline = () => {};
    unmountedCreates.set(correlationId, () => {
      unwatch();
      disposeDeadline();
    });
    unwatch = adapter.watchCreate(correlationId, {
      created(sessionId) {
        release();
        if (!ownsSlot()) {
          adapter.close(sessionId);
          return;
        }
        slot.pendingStart = { kind: 'answered', correlationId, sessionId };
        record(sessionId);
      },
      refused() { release(); }
    });
    disposeDeadline = startPendingAttempt({
      correlationId,
      timeoutMs: adapter.createSilenceMs,
      onSilence: release
    });
  }

  /** The chat came up bound already (a setup re-run, a process bound before its attach). */
  function adopt(sessionId: string) {
    boundSessionId = sessionId;
  }

  /**
   * A `*:created` (or spawned) answer. Binds only when it carries the id of the attempt in
   * flight and the chat is not bound yet. True when it bound.
   */
  function bind(correlationId: string | null | undefined, sessionId: string): boolean {
    if (!correlationId || correlationId !== currentCorrelationId) return false;
    if (boundSessionId) return false;
    settle();
    pendingCreateId = null;
    attachingSessionId = null;
    slot.pendingStart = null;
    boundSessionId = sessionId;
    gone = false;
    // The session exists — resumed, or fresh after a refused resume. Only now is the recovered
    // transcript this chat replaced no longer the one copy of the conversation.
    closeSuperseded();
    return true;
  }

  /** The bound session is let go of (a stuck CLI killed before a respawn). */
  function unbind() {
    boundSessionId = null;
    gone = false;
  }

  /** The attach is proven without a created (a pipes process's first replayed byte). */
  function confirmAttach() {
    settle();
    attachingSessionId = null;
    slot.pendingStart = null;
  }

  /** The start ended without a session: refused, or the agent exited during its handshake. */
  function startFailed() {
    settle();
    if (!boundSessionId) {
      pendingCreateId = null;
      slot.pendingStart = null;
    }
  }

  /**
   * An unbound attach was refused. Only the host's typed proof forgets the record; another
   * window's hold offers the takeover; anything else is "could not verify" — the record stays,
   * the loss is reported with a retry, and the panel offers it too. Returns what the panel shows.
   */
  function refuseAttach(payload: { code?: unknown; holderClientId?: unknown; error: string }): StartFailure | null {
    const sessionId = attachingSessionId;
    settle();
    replaying = false;
    attachingSessionId = null;
    slot.pendingStart = null;
    if (!sessionId) return null;
    if (provesSessionGone(payload)) {
      gone = true;
      adapter.forgetRecord(sessionId);
      return null;
    }
    const holder = heldElsewhereHolder(payload);
    if (holder) return takeoverOffer(() => { hooks.renewCorrelationId?.(); attach(sessionId, holder); });
    const retry = () => { hooks.renewCorrelationId?.(); attach(sessionId); };
    if (adapter.sessionManagerId) {
      interruptions.report({
        sessionManagerId: adapter.sessionManagerId,
        sessionIds: [sessionId],
        reason: 'unverified',
        what: adapter.what,
        detail: payload.error,
        retry
      });
    }
    return { message: payload.error, onRetry: retry };
  }

  function closeSuperseded() {
    const id = supersededSessionId;
    if (!id) return;
    supersededSessionId = null;
    (adapter.closeSuperseded ?? adapter.close)(id);
  }

  /**
   * Outlives the chat, on purpose and narrowly: ends the one session an abandoned create turns
   * into. Matched on that create's correlation id and nothing else, and gone once the create is
   * answered either way, goes silent, or the link drops — when it says so rather than leak quietly.
   */
  function closeWhenCreated(correlationId: string, opts: { report?: boolean } = {}) {
    let dispose = () => {};
    const unwatch = adapter.watchCreate(correlationId, {
      created(sessionId) {
        dispose();
        adapter.close(sessionId);
      },
      refused() { dispose(); }
    });
    const disposeDeadline = startPendingAttempt({
      correlationId,
      timeoutMs: adapter.createSilenceMs,
      onSilence: () => {
        dispose();
        // A create the user closed on: say an agent may be running that nothing will close. (A
        // create a Retry superseded already went silent once and was reported as a failed start.)
        if (opts.report !== false) reportUnconfirmedStartClose(adapter.label);
      }
    });
    dispose = () => {
      unwatch();
      disposeDeadline();
    };
  }

  /**
   * The chat's component goes. `closing` (the user closed it — `AiChatSession.closing`, a plain
   * field) ends what this chat owns; anything else is an incidental unmount that ends nothing.
   */
  function teardown(closing: boolean) {
    settle();
    if (!closing) {
      // An incidental unmount ends nothing — and with a create still out, the answer must not be
      // lost with the handler that would have bound it.
      if (!boundSessionId && pendingCreateId && slot.pendingStart?.kind === 'create'
        && slot.pendingStart.correlationId === pendingCreateId) {
        holdCreateForRemount(pendingCreateId);
      }
      return;
    }
    if (boundSessionId) {
      // Closed to be restarted, not discarded: the transcript and record stay until the
      // replacement's own session exists. Already gone: nothing left to end.
      if (!restartRequested && !gone) adapter.close(boundSessionId);
    } else if (attachingSessionId) {
      // Closed while its attach was in flight: never bound, but the id is known.
      adapter.close(attachingSessionId);
    } else if (pendingCreateId) {
      // Closed before the create was answered: no id to close yet, and the handler that would
      // have learned it is gone with the component.
      closeWhenCreated(pendingCreateId);
    }
    slot.pendingStart = null;
    // The user closed this chat (not: it was unmounted) before its session ever came up: the
    // recovered chat it replaced goes with it — closing is the act that discards a transcript.
    closeSuperseded();
  }

  return {
    create,
    attach,
    resumePending,
    takeAnswered,
    adopt,
    bind,
    unbind,
    confirmAttach,
    startFailed,
    refuseAttach,
    teardown,
    settle,
    /** The correlation id of the attempt now in flight, if any. */
    get currentCorrelationId() { return currentCorrelationId; },
    /** True when `correlationId` is the attempt now in flight's. */
    isCurrent: (correlationId: string | null | undefined) =>
      !!correlationId && correlationId === currentCorrelationId,
    get boundSessionId() { return boundSessionId; },
    get attachingSessionId() { return attachingSessionId; },
    get pendingCreateId() { return pendingCreateId; },
    /** A deadline is running on a start. */
    get starting() { return slot.pendingStart !== null; },
    get replaying() { return replaying; },
    endReplay() { replaying = false; },
    /** The session is PROVEN gone (exit, not-found) and its record forgotten. */
    markGone() { gone = true; },
    get gone() { return gone; },
    /** The user took the recovered notice's restart. */
    requestRestart() { restartRequested = true; },
    /** The recovered chat this one replaces (the overlay's `restartOf`), or null. */
    setSuperseded(sessionId: string | null) { supersededSessionId = sessionId; },
    closeSuperseded
  };
}

export type AgentChatLifecycle = ReturnType<typeof createAgentChatLifecycle>;
