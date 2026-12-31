/**
 * The start-and-end lifecycle of one agent chat — `/acp`, `/claude` — as ONE state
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
 * The same is true of everything the agent sends AFTER it is bound. An unmounted chat's agent
 * keeps running on its host and its output keeps arriving, and the handlers that would have shown
 * it went with the component: the remount showed a transcript with a hole in it, a turn that never
 * ended (its idle went past too), and no sign of a permission prompt the agent was now blocked on.
 * So a chat registers its session handlers through the lifecycle (`on`), and an incidental unmount
 * of a chat that has a session — bound, attaching, or created while unmounted — holds that
 * session's events at store level (`holdSessionEvents`); the remount hands them, in order, to its
 * own freshly registered handlers (`deliverHeld`) and the hold is released. The same shape as the
 * process store's early output for /claude: a hand-off of what the host already sent, never a
 * second copy of the conversation — the chat's handlers stay the only interpreter.
 *
 * Re-attaching on remount (the host replays its journal) was the alternative and is wrong here:
 * the journal holds the AGENT's side only — the user's prompts are this chat's — so rebuilding
 * from it would erase the user's half of the conversation on every desktop switch, and its
 * transcript is capped, so a long conversation would lose its head too.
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
import { on as onMessage } from '$lib/stores/messages';
import { matchesCorrelation } from '$lib/stores/rpc';
import { contextRestored } from '$lib/utils/auto-resume';

/**
 * A start this chat sent and has not yet BOUND. Kept on the chat's session across remounts.
 * `answered`: a create whose answer arrived while no chat was mounted — the session exists and its
 * desktop record is written; the next mount binds it (`takeAnswered`). `resumeRefused`: the agent did
 * not take the old conversation back, which the mount must still learn.
 */
export type PendingStart =
  | { kind: 'create'; correlationId: string }
  | { kind: 'attach'; correlationId: string; sessionId: string }
  | { kind: 'answered'; correlationId: string; sessionId: string; resumeRefused?: true };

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

/**
 * Session events that arrived while no chat for the session was mounted, by session id. Module
 * scope for the same reason as {@link unmountedCreates}. `replaying`: the unmount came inside an
 * attach's replay, so what is held up to its closing `*.attached` is history, not live.
 */
interface HeldSession {
  /** Kept events are `events[head..]`: eviction advances `head`, so it costs O(1), not a shift. */
  events: { type: string; payload: unknown }[];
  head: number;
  dropped: number;
  replaying: boolean;
  /** The ceiling now in force: {@link MAX_HELD_EVENTS}, then {@link MAX_AGED_HELD_EVENTS}. */
  cap: number;
  dispose: () => void;
}
const heldSessions = new Map<string, HeldSession>();

/**
 * Per held session. Generous next to any turn a user is away for (a streamed token is one event),
 * and a ceiling for an agent that streams into a chat nobody ever shows again. On overflow the
 * OLDEST go — what the host says last (idle, the closing `*.attached`, a prompt) is what the chat
 * must not miss — and the remount says how many were not kept.
 */
export const MAX_HELD_EVENTS = 20_000;

/**
 * The age-out. A hold is a hand-off across a desktop or tab switch; one no remount has taken for
 * this long is most likely a chat that will never be shown again (its desktop was shut down, its
 * overlay replaced), and held at full size it pinned up to {@link MAX_HELD_EVENTS} payloads per
 * session for the life of the page. Past this age it shrinks to its newest
 * {@link MAX_AGED_HELD_EVENTS} — the tail is what decides the chat's state on a remount (idle, a
 * prompt, the closing `*.attached`), and the remount still says how much was not kept. It keeps
 * listening rather than ending, because a chat that IS shown again must not miss its idle.
 */
export const HELD_SESSION_FULL_MS = 10 * 60_000;
export const MAX_AGED_HELD_EVENTS = 500;

/** How many sessions may be held at once; the oldest hold goes first, as in the process store. */
export const MAX_HELD_SESSIONS = 32;

function heldCount(held: HeldSession): number {
  return held.events.length - held.head;
}

/** Evicts from the head down to `held.cap`, compacting the array once the dead prefix dominates. */
function trimHeld(held: HeldSession) {
  const overflow = heldCount(held) - held.cap;
  if (overflow > 0) {
    held.head += overflow;
    held.dropped += overflow;
  }
  if (held.head > 1024 && held.head * 2 > held.events.length) {
    held.events = held.events.slice(held.head);
    held.head = 0;
  }
}

function releaseHeld(sessionId: string): HeldSession | undefined {
  const held = heldSessions.get(sessionId);
  if (!held) return undefined;
  heldSessions.delete(sessionId);
  held.dispose();
  return held;
}

/** Diagnostics and tests: how many sessions are held, and how many events in all. */
export function heldSessionCounts(): { sessions: number; events: number } {
  let events = 0;
  for (const held of heldSessions.values()) events += heldCount(held);
  return { sessions: heldSessions.size, events };
}

/**
 * Holds `sessionId`'s events of `types` until a chat for it remounts. An event is the session's
 * when it names the session, or — for an attach still in flight, whose refusal may name only its
 * request — when it carries `correlationId`.
 */
function holdSessionEvents(
  sessionId: string, types: readonly string[], correlationId: string | null, replaying: boolean
) {
  if (types.length === 0) return;
  // Already held (a hold no remount took): this one replaces it, keeping what it had not yet
  // delivered — those events arrived first.
  const previous = releaseHeld(sessionId);
  if (!previous && heldSessions.size >= MAX_HELD_SESSIONS) {
    const oldest = heldSessions.keys().next().value;
    if (oldest !== undefined) releaseHeld(oldest);
  }
  const held: HeldSession = {
    events: previous ? previous.events.slice(previous.head) : [],
    head: 0,
    dropped: previous?.dropped ?? 0,
    replaying: previous?.replaying || replaying,
    cap: MAX_HELD_EVENTS,
    dispose: () => {}
  };
  const unsubs = types.map((type) => onMessage<{ sessionId?: unknown; correlationId?: unknown } | null>(type, (payload) => {
    const ours = payload?.sessionId === sessionId
      || (!!correlationId && payload?.correlationId === correlationId);
    if (!ours) return;
    held.events.push({ type, payload });
    if (heldCount(held) > held.cap) trimHeld(held);
  }));
  const ageOut = setTimeout(() => {
    held.cap = MAX_AGED_HELD_EVENTS;
    trimHeld(held);
    // Release the evicted payloads now, not at the next compaction.
    held.events = held.events.slice(held.head);
    held.head = 0;
  }, HELD_SESSION_FULL_MS);
  held.dispose = () => {
    clearTimeout(ageOut);
    for (const unsub of unsubs) unsub();
  };
  heldSessions.set(sessionId, held);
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
   * it turned into a session after all (`resumeRefused`: a fresh one, not the conversation asked for),
   * `refused` when the host refused it. Returns the unsubscribe.
   */
  watchCreate(
    correlationId: string,
    outcome: { created(sessionId: string, resumeRefused?: boolean): void; refused(): void }
  ): () => void;
  /**
   * Records, without the component, what binding a session to this chat records — the desktop
   * linkage a reload restores from, owned by the chat slot's `ownerProcessId`. Called when this
   * chat's create is answered while it is unmounted. Optional: an adapter without it keeps the
   * old behaviour (the remount waits for the answer itself).
   */
  recordUnmountedBinding?(sessionId: string): void;
}

/**
 * The one `watchCreate`: the create's `created` message names the new session in `idField`, and
 * any of `refusedOn` answering the same correlation id refuses it.
 *
 * The three chats each hand-wrote this with `payload.correlationId === correlationId`, which is
 * not the correlation rule (`matchesCorrelation`: either id spelling, blank never matches) and
 * which handed `created` an undefined id when an answer named no session.
 */
export function watchCreateOn(spec: {
  created: string;
  idField: 'sessionId' | 'processId';
  refusedOn: readonly string[];
}): AgentChatAdapter['watchCreate'] {
  return (correlationId, outcome) => {
    const unsubs = [
      onMessage<Record<string, unknown>>(spec.created, (payload) => {
        if (!matchesCorrelation(payload, correlationId)) return;
        const id = payload?.[spec.idField];
        if (typeof id === 'string' && id !== '') outcome.created(id, contextRestored(payload) === false);
      }),
      ...spec.refusedOn.map((type) => onMessage<unknown>(type, (payload) => {
        if (matchesCorrelation(payload, correlationId)) outcome.refused();
      }))
    ];
    return () => { for (const unsub of unsubs) unsub(); };
  };
}

export interface AgentChatLifecycleHooks {
  /** The start went silent, or the link dropped. `retry` starts it again under a fresh id. */
  onSilent(kind: 'create' | 'attach', retry: () => void): void;
  /** Mints a fresh id on the chat's session before a retry, when the protocol sends under it. */
  renewCorrelationId?(): void;
  /**
   * The hold of this chat's session events while it was unmounted overflowed: `count` of the
   * oldest were not kept. Called on the remount, before what WAS kept is delivered.
   */
  onHeldDropped?(count: number): void;
}

export interface AgentChatSessionSlot {
  /** See {@link PendingStart}. A plain field — read from a teardown. */
  pendingStart: PendingStart | null;
  /**
   * The attempts a Retry or a takeover replaced: their late answers are not this chat's. On the session
   * because an answer can come after the chat was unmounted and shown again.
   */
  readonly replacedAttempts: Set<string>;
  /** Closing takes the chat off the desktop and ends nothing on its host (`AiChatSession.keepOnHost`). */
  readonly keepOnHost: boolean;
  /** An attach that proved nothing says so here: the agent may run (`AiChatSession.agentMayRun`). */
  agentMayRun: boolean;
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
  /**
   * This mount's session-event handlers, by message type (`on`). What an unmount holds, and what
   * the remount's handlers receive the held events through.
   */
  const sessionHandlers = new Map<string, (payload: unknown) => void>();

  /**
   * Registers a handler for one of this chat's SESSION events (deltas, tool calls, prompts, idle,
   * the create/attach answers — anything that names the session). Registered here rather than
   * with the bus directly so an incidental unmount can hold the session's events until the
   * remount (see the module note). Returns the unsubscribe.
   */
  function on<T>(type: string, handler: (payload: T) => void): () => void {
    sessionHandlers.set(type, handler as (payload: unknown) => void);
    return onMessage<T>(type, handler);
  }

  /**
   * Hands this mount's handlers what was held for its session while no chat was mounted, in the
   * order it arrived, and releases the hold. Call at the end of setup, after the start decision
   * (a resumed attach's held answer binds through the created handler like a live one would).
   */
  function deliverHeld() {
    const sessionId = boundSessionId ?? attachingSessionId;
    if (!sessionId) return;
    const held = releaseHeld(sessionId);
    if (!held) return;
    // Unmounted inside an attach's replay: what follows up to its `*.attached` is history.
    if (held.replaying) replaying = true;
    if (held.dropped > 0) hooks.onHeldDropped?.(held.dropped);
    for (let i = held.head; i < held.events.length; i++) {
      const { type, payload } = held.events[i];
      sessionHandlers.get(type)?.(payload);
    }
  }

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
        if (kind === 'attach') {
          replaying = false;
          slot.agentMayRun = true;
        }
        hooks.onSilent(kind, () => {
          const abandoned = kind === 'create' ? pendingCreateId : null;
          hooks.renewCorrelationId?.();
          resend();
          if (abandoned && abandoned !== pendingCreateId) closeWhenCreated(abandoned, { report: false });
        });
      }
    });
  }

  function makeCurrent(correlationId: string) {
    if (currentCorrelationId) slot.replacedAttempts.add(currentCorrelationId);
    slot.replacedAttempts.delete(correlationId);
    currentCorrelationId = correlationId;
  }

  /**
   * True for a refusal of an attempt that is not the one in flight. A refused attach names the session,
   * which every attempt of this chat (and another window's) shares, so the session id alone took the late
   * refusal of a replaced attach for the answer to its retry: the start was given up while its agent was
   * still coming, and closing the chat then left that agent running. Once bound, errors carry the ids of other
   * requests (a Stop), so only an attempt known to be replaced counts.
   */
  function refusesAnotherAttempt(correlationId: string | null | undefined): boolean {
    if (!correlationId || correlationId === currentCorrelationId) return false;
    return boundSessionId ? slot.replacedAttempts.has(correlationId) : true;
  }

  function create() {
    attachingSessionId = null;
    const correlationId = adapter.sendCreate();
    makeCurrent(correlationId);
    pendingCreateId = correlationId;
    slot.pendingStart = { kind: 'create', correlationId };
    arm('create', correlationId, create);
  }

  function attach(sessionId: string, takeover?: string) {
    replaying = true;
    attachingSessionId = sessionId;
    const correlationId = adapter.sendAttach(sessionId, takeover);
    makeCurrent(correlationId);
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
    return bind(pending.correlationId, pending.sessionId, pending.resumeRefused) ? pending.sessionId : null;
  }

  /**
   * Hands an unanswered create to the store for the time no chat is mounted. Its answer is then
   * recorded on the slot (`answered`) and on the desktop (`recordUnmountedBinding`) — or, if the
   * chat was closed or reopened for something else meanwhile (the slot no longer names this
   * create), the session it turned into is closed, since nothing will ever bind it. A refusal
   * leaves the slot as it is: nothing was started, and the remount reports the start as failed.
   * Released when a remount takes the start back or the answer arrives, and not before: an answer
   * that is merely late started an agent all the same, and nobody else would hear of it.
   */
  function holdCreateForRemount(correlationId: string, sessionEventTypes: readonly string[]) {
    const record = adapter.recordUnmountedBinding?.bind(adapter);
    if (!record) return;
    releaseUnmountedCreate(correlationId);
    const ownsSlot = () => slot.pendingStart?.kind === 'create' && slot.pendingStart.correlationId === correlationId;
    const release = () => releaseUnmountedCreate(correlationId);
    let unwatch = () => {};
    unmountedCreates.set(correlationId, () => unwatch());
    unwatch = adapter.watchCreate(correlationId, {
      created(sessionId, resumeRefused) {
        release();
        if (!ownsSlot()) {
          adapter.close(sessionId);
          return;
        }
        slot.pendingStart = { kind: 'answered', correlationId, sessionId, ...(resumeRefused ? { resumeRefused } : {}) };
        record(sessionId);
        // What the new agent says next (its answer to the initial prompt) is the remount's too.
        holdSessionEvents(sessionId, sessionEventTypes, null, false);
      },
      refused() { release(); }
    });
  }

  /** The chat came up bound already (a setup re-run, a process bound before its attach). */
  function adopt(sessionId: string) {
    boundSessionId = sessionId;
  }

  /**
   * A `*:created` (or spawned) answer. Binds only when it carries the id of the attempt in
   * flight and the chat is not bound yet. True when it bound. `resumeRefused`: the agent started a
   * fresh conversation instead of the one it was asked to resume.
   */
  function bind(correlationId: string | null | undefined, sessionId: string, resumeRefused = false): boolean {
    if (!correlationId || correlationId !== currentCorrelationId) return false;
    if (boundSessionId) return false;
    settle();
    pendingCreateId = null;
    attachingSessionId = null;
    slot.pendingStart = null;
    boundSessionId = sessionId;
    gone = false;
    // It has its agent: what an earlier attach reported, with a Retry of its own, is over.
    interruptions.recovered(sessionId);
    // Resumed: the conversation goes on in this session, so the recovered chat it replaced is closed.
    // Refused: the recovered transcript is still the only copy of the conversation, and closing it
    // deletes it. It stays, with its record, until the user closes it.
    if (resumeRefused) supersededSessionId = null;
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
      slot.agentMayRun = false;
      adapter.forgetRecord(sessionId);
      return null;
    }
    slot.agentMayRun = true;
    const holder = heldElsewhereHolder(payload);
    if (holder) return takeoverOffer(() => { hooks.renewCorrelationId?.(); attach(sessionId, holder); });
    // Attached by then, a retry would have the host say the whole conversation again.
    const retry = () => {
      if (boundSessionId) return;
      hooks.renewCorrelationId?.();
      attach(sessionId);
    };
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
   * answered either way. A create the user closed on is reported when it goes silent or the link
   * drops, and its answer is still listened for: an agent that starts after that is closed too.
   */
  function closeWhenCreated(correlationId: string, opts: { report?: boolean } = {}) {
    let unwatch = () => {};
    let disposeDeadline = () => {};
    const answered = () => {
      unwatch();
      disposeDeadline();
    };
    unwatch = adapter.watchCreate(correlationId, {
      created(sessionId) {
        answered();
        adapter.close(sessionId);
      },
      refused: answered
    });
    // A create a Retry superseded already went silent once and was reported as a failed start.
    if (opts.report === false) return;
    disposeDeadline = startPendingAttempt({
      correlationId,
      timeoutMs: adapter.createSilenceMs,
      onSilence: () => {
        disposeDeadline();
        reportUnconfirmedStartClose(adapter.label);
      }
    });
  }

  /**
   * The chat's component goes. `closing` (the user closed it — `AiChatSession.closing`, a plain
   * field) ends what this chat owns; anything else is an incidental unmount that ends nothing.
   */
  function teardown(closing: boolean) {
    settle();
    if (!closing) {
      // An incidental unmount ends nothing — and nothing the host sends meanwhile may be lost with
      // the handlers that would have shown it: the bound session's output, an attach's answer and
      // replay, or the answer to a create still out.
      const types = [...sessionHandlers.keys()];
      if (boundSessionId) {
        if (!gone) holdSessionEvents(boundSessionId, types, null, replaying);
      } else if (attachingSessionId && slot.pendingStart?.kind === 'attach') {
        holdSessionEvents(attachingSessionId, types, slot.pendingStart.correlationId, true);
      } else if (pendingCreateId && slot.pendingStart?.kind === 'create'
        && slot.pendingStart.correlationId === pendingCreateId) {
        holdCreateForRemount(pendingCreateId, types);
      }
      return;
    }
    if (slot.keepOnHost) {
      slot.pendingStart = null;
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
    on,
    deliverHeld,
    create,
    attach,
    resumePending,
    takeAnswered,
    adopt,
    bind,
    unbind,
    confirmAttach,
    startFailed,
    refusesAnotherAttempt,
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
    /** The record of the session this chat is bound to is replayed though this chat did not ask. False when it is bound to another. */
    followReplay(sessionId: string): boolean {
      if (sessionId !== boundSessionId) return false;
      replaying = true;
      return true;
    },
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
