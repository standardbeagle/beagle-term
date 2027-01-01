/**
 * An `/acp` chat's link to its agent on the host: create, attach, bind, and what ends it — the agent exited, was taken
 * over by another window, answered with an error, or is only a saved record. The start-and-end machine is
 * `agent-chat-lifecycle.ts`; this is ACP's messages and what the chat shows for each.
 */
import { pageOpened } from './chat-history';
import { pointOfNotification } from './chat-record';
import { flushSync, untrack } from 'svelte';
import { acpChatStateOf } from './acp-chat-state.svelte';
import { acpMcpFacts } from './acp-mcp-preferences.svelte';
import { acpPermissionFields, parseAcpPermission } from './acp-permission.svelte';
import type { AcpPrompts } from './acp-prompts.svelte';
import { listenToAcpStream } from './acp-stream';
import { recordAgentAttachment } from './agent-attachment';
import { DISPLACED_MESSAGE } from './agent-attempt';
import { createAgentChatLifecycle, watchCreateOn, type StartFailure } from './agent-chat-lifecycle';
import { closeAgentSession } from './agent-close';
import { agentTurns, readTurnState } from './agent-turns.svelte';
import { endStreaming, noteHeldDropped, SIGNED_OUT, systemNote, type AgentExit, type AiChatInit, type AiChatSession } from './ai-chat.svelte';
import { autoContinueFields } from './auto-continue.svelte';
import { applyAttachedQueue } from './chat-queue-state.svelte';
import { parseTurnFold } from './chat-turn-fold';
import { send, onConnectionChange } from './messages';
import { chatInitFromRecord, chatRestart } from './resume-records';
import { openedWith } from './user-open';
import { mcpWithheldNotice } from '$lib/utils/acp-mcp-notice';
import { contextRestored, continuedPrompt, freshConversationNotice, shouldAutoResume } from '$lib/utils/auto-resume';
import { endedForGood, exitReason, reportedExitCode, type ExitReport } from '$lib/utils/exit-status';
import { parseResumeRecord, type ResumeRecord } from '$lib/utils/process-resume';

/** The chat's props, read at each use. AcpChat documents them. */
export interface AcpChatContext {
  readonly session: AiChatSession;
  readonly command?: string;
  readonly initialPrompt?: string;
  readonly cwd?: string;
  readonly sessionManagerId?: string;
  readonly desktopId?: string;
  readonly ownerProcessId?: string;
  readonly attachSessionId?: string;
  readonly resumeAgentSessionId?: string;
  readonly permission?: string;
  readonly openedByCaller?: boolean;
  readonly onRestart?: (init: AiChatInit) => void;
  readonly onContinueInClaude?: (init: AiChatInit) => void;
  /** Opens another chat with this init, beside this one. */
  readonly onOpenBeside?: (init: AiChatInit) => void;
}

/**
 * Silence budget for a create. Generous, because `session/new` is where a real agent loads its
 * config — measured at ~6s for opencode, longer on a cold remote — and a slow start must not be
 * reported as a failed one. A create with no deadline at all left the panel on "Starting…"
 * forever when the host never answered, with Close as the only control.
 */
const CREATE_SILENCE_MS = 60_000;

/**
 * Silence budget for a reattach. Deliberately longer than the 15s liveness check upstream: the
 * host has to open the journal and replay a transcript, and a slow replay must not be reported
 * as a dead one.
 */
const ATTACH_SILENCE_MS = 20_000;

/** Call while the chat's component is created: it re-attaches when a reconnect asks for it. */
export function createAcpSessionLink(chat: AcpChatContext, prompts: AcpPrompts) {
  const { session } = chat;
  const kept = acpChatStateOf(session);
  const { activity, terminals } = kept;

  /** What the host says this session runs (`acp:attached`), for a chat brought back without its command. */
  let attachedCommand = $state('');

  /** Set when a start was neither confirmed nor refused, or refused — see AiChat's `reattachFailure`. */
  let reattachFailure = $state<StartFailure | null>(null);

  /**
   * Set when `acp:attached` says the transcript came from a previous session daemon: the
   * conversation is on screen, the agent behind it is not. Rendered by AiChat as a standing
   * notice; Close is what retires the record (acp:close drops the journal entry and its file).
   */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);

  /** A replay of the record follows, which rebuilds the chat: what it holds is cleared rather than doubled. */
  function clearForReplay() {
    kept.pendingPermission = null;
    kept.answeredPermissions = [];
    kept.replayedPermissions = [];
    kept.questions.clear();
    kept.results.clear();
    kept.plan.clear();
    session.isProcessing = false;
    session.messages = [];
    session.olderBefore = null;
    session.stats.recordAgain();
  }

  /*
   * A reconnect's re-verify came to this chat (overlay-manager applyAgentRestore). Nothing its agent did while the link was
   * down reached this window, and nothing it does from now on would before the window attaches again: a chat that claims a
   * live agent does so. The daemon's `acp:attached` then says how it stands. Running: with the question it waits on. Exited, or
   * ended with a daemon that was replaced: over, without a question whose answer would reach no agent, and with Resume.
   */
  $effect(() => {
    void session.recheckRequest;
    if (!session.takeRecheck()) return;
    untrack(() => {
      const id = session.sessionId;
      // Exited, recovered already, or never bound: it claims no live agent, so there is nothing to put right.
      if (!id || !session.isConnected) return;
      lifecycle.unbind();
      session.renewCorrelationId();
      flushSync(() => {
        clearForReplay();
        session.updateStatus('Reattaching...', session.lastResponse);
      });
      lifecycle.attach(id);
    });
  });

  /**
   * The level a chat started in this one's place carries: the one this chat last had, so a Retry or Start over never
   * goes back to the flag its command was typed with. Allow all was the user's here, so only a lower level still
   * says a caller opened the chat.
   */
  function carriedPermission(): { permission?: string; openedByCaller?: boolean } {
    const level = kept.permission ?? chat.permission;
    return {
      ...(level ? { permission: level } : {}),
      ...(chat.openedByCaller && kept.permission !== 'allow-all' ? { openedByCaller: true } : {})
    };
  }

  /**
   * The signed-out card's Retry (D9): re-creates the session — a fresh agent process that reads the
   * login the user just made — through the overlay's restart, the same close-and-reopen a recovered
   * chat's Restart uses. The signed-out session is retired only once the new one exists. The prompt the
   * chat was opened with goes again, unless there is a conversation to go on with: a signed-out agent never received it.
   */
  const retrySignIn = $derived(chat.onRestart ? () => {
    const conversation = kept.signedOut?.conversation;
    lifecycle.requestRestart();
    chat.onRestart?.({
      ...(chat.command ? { command: chat.command } : {}),
      ...(chat.cwd ? { cwd: chat.cwd } : {}),
      // The conversation holds the prompt already.
      ...(conversation ? { resumeAgentSessionId: conversation }
        : chat.initialPrompt ? { initialPrompt: chat.initialPrompt } : {}),
      ...chosenSettings(),
      ...carriedPermission()
    });
  } : undefined);

  /** Started here and told nothing: another chat in its place loses nothing. */
  function unused(): boolean {
    return !chat.attachSessionId && !chat.resumeAgentSessionId && !chat.initialPrompt && !session.isProcessing && !session.agentExit
      && !session.messages.some((m) => m.role !== 'system') && kept.queue.items.length === 0
      && !session.inputValue.trim() && session.attachments.items.length === 0;
  }

  /**
   * Goes on with one of the agent's earlier conversations: in this chat's place while nothing was said here, else beside it.
   * No permission level goes along: the host knows the one the conversation had.
   */
  function openConversation(id: string, cwd: string): void {
    const command = chat.command || attachedCommand;
    const init = {
      ...(command ? { command } : {}), cwd, resumeAgentSessionId: id, ...(chat.openedByCaller ? { openedByCaller: true } : {})
    };
    if (unused() && chat.onRestart) {
      lifecycle.requestRestart();
      chat.onRestart({ ...init, fromList: true, replacesUnused: true });
    } else chat.onOpenBeside?.({ ...init, fromList: true });
  }

  /** Resumed by itself once: a recovered chat a server replace cut off mid-turn (the daemon's verdict, auto-resume.ts). */
  let autoResumed = false;
  function autoResumeIfCutOff(continuable: unknown, resumes: boolean) {
    if (autoResumed || !shouldAutoResume(continuable, resumes) || !recoveredNotice?.onRestart) return;
    autoResumed = true;
    const resume = recoveredNotice.onRestart;
    console.info('[acp] resuming a chat the session server replace cut off, by itself');
    queueMicrotask(resume);
  }

  /** Says that the agent is gone and offers the way on. True when that is to resume its conversation. */
  function showOver(said: string, record: ResumeRecord | null, agent: { command?: string | null; cwd?: string | null }): boolean {
    const command = agent.command ?? chat.command;
    const cwd = agent.cwd ?? chat.cwd;
    const restart = chatRestart('acp', record, { ...(command ? { command } : {}), ...(cwd ? { cwd } : {}) });
    recoveredNotice = {
      message: `${said} ` + (restart.resumes
        ? 'Resume asks the agent to continue this conversation.'
        : 'Close this chat to discard it, or Start over for a new conversation.'),
      ...(chat.onRestart ? {
        onRestart: () => {
          lifecycle.requestRestart();
          chat.onRestart?.({ ...restart.init, ...carriedPermission() });
        },
        restartLabel: restart.label
      } : {})
    };
    return restart.resumes;
  }

  /**
   * The agent ended by itself in front of the user: what a reload would offer, at once. The daemon forgets the resume
   * record of an agent that ended by itself, so there is none to resume.
   */
  function showEnded(exit: AgentExit) {
    showOver(`This agent ended${exitReason(exit.exitCode)}.`, null, exit);
  }

  /**
   * The continuation the daemon sent as this resumed chat's first prompt (a replace cut it off mid-turn): shown as
   * the user's message it stands for, so the answer below it reads as an answer to something.
   */
  function showContinued(sess: AiChatSession, payload: unknown) {
    // A resume the agent could not honour: say so before anything else, since the transcript above reads like
    // context the agent shares and it does not. The daemon never sends a continuation in this case.
    const toolsNotice = mcpWithheldNotice(payload);
    if (toolsNotice) {
      flushSync(() => {
        sess.messages = [...sess.messages, { id: crypto.randomUUID(), role: 'system', content: toolsNotice, timestamp: new Date() }];
      });
    }
    if (contextRestored(payload) === false) {
      flushSync(() => {
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(), role: 'system', content: freshConversationNotice('the agent'), timestamp: new Date()
        }];
      });
    }
    const text = continuedPrompt(payload);
    if (!text) return;
    flushSync(() => {
      sess.isProcessing = true;
      sess.updateStatus('Thinking...', sess.lastResponse);
      sess.messages = [...sess.messages, { id: crypto.randomUUID(), role: 'user', content: text, timestamp: new Date() }];
    });
  }

  /** What a new chat was asked to run on. A resumed conversation keeps what it had. */
  function chosenSettings() {
    const { model, effort } = (session.init ?? {}) as { model?: unknown; effort?: unknown };
    return chat.resumeAgentSessionId ? {} : { ...(typeof model === 'string' ? { model } : {}), ...(typeof effort === 'string' ? { effort } : {}) };
  }

  /**
   * Create / attach / bind / close — the machine all three agent chats share
   * (agent-chat-lifecycle.ts). This chat supplies only ACP's messages and payloads. Both go out
   * under the session's correlation id, which a retry renews, so the abandoned attempt's late
   * `acp:created` cannot bind the chat.
   */
  let askedForChosen = false;
  const lifecycle = createAgentChatLifecycle({
    label: 'the agent',
    what: '/acp agent chat',
    get sessionManagerId() { return chat.sessionManagerId; },
    createSilenceMs: CREATE_SILENCE_MS,
    attachSilenceMs: ATTACH_SILENCE_MS,
    sendCreate() {
      reattachFailure = null;
      // A restart of a recovered chat takes over that chat's prompt queue (the daemon moves it).
      const adoptQueueOf = typeof session.init?.restartOf === 'string' && session.init.restartOf
        ? session.init.restartOf : undefined;
      // Only the first try: a Retry may find the conversation with the agent of the try before, which the host takes back.
      const fromList = session.init?.fromList === true && !askedForChosen;
      askedForChosen = true;
      send('acp:create', {
        command: chat.command, initialPrompt: chat.initialPrompt, cwd: chat.cwd, correlationId: session.correlationId, sessionManagerId: chat.sessionManagerId,
        resumeAgentSessionId: chat.resumeAgentSessionId, ...(fromList ? { notIfOpen: true } : {}), ...(adoptQueueOf ? { adoptQueueOf } : {}),
        ...(chat.resumeAgentSessionId ? autoContinueFields() : {}),
        ...acpPermissionFields(chat.permission, chat.openedByCaller),
        ...chosenSettings(),
        ...openedWith(session.init),
        // Settings → Add-ons, as facts: the daemon on the agent's host decides what is offered.
        mcp: acpMcpFacts()
      });
      return session.correlationId;
    },
    sendAttach(sessionId, takeover) {
      reattachFailure = null;
      kept.replayedPermissions = [];
      // The host answers every attach with the whole conversation. A retry goes out under a fresh id, so
      // only its own answer binds, and the slow first one's replay is not shown as well.
      send('acp:attach', {
        sessionId, correlationId: session.correlationId, sessionManagerId: chat.sessionManagerId,
        // Only ever the holder a refusal named, after the user chose to displace it.
        ...(takeover ? { takeover } : {})
      });
      return session.correlationId;
    },
    // The record is forgotten by the close's answer, never alongside it — see agent-close.
    close(sessionId) { void closeAgentSession('acp:close', sessionId); },
    forgetRecord(sessionId) { send('desktop:forgetAttachment', { id: sessionId }); },
    watchCreate: watchCreateOn({
      created: 'acp:created', idField: 'sessionId', refusedOn: ['acp:error', 'acp:exited']
    }),
    /**
     * This chat's create was answered while it was unmounted (a tab or desktop switch in the
     * second a create takes). The agent is running; record it on the desktop now, under the chat
     * slot's own owner, so a reload restores it even if this chat is never shown again. The
     * remount binds it (`takeAnswered`) — the same gap /claude had.
     */
    recordUnmountedBinding(sessionId) {
      if (chat.desktopId) recordAgentAttachment(chat.desktopId, sessionId, 'acp', chat.command ?? '', chat.ownerProcessId, chat.sessionManagerId, chat.cwd);
    }
  }, {
    onSilent(kind, retry) {
      // A timer or a dropped link, outside Svelte's event handling — paint the failure now.
      // Deliberately NOT desktop:forgetAttachment: we could not verify, which is not the same as
      // gone, and deleting the record would strand a running agent for good.
      session.updateStatus(kind === 'create' ? 'Could not start' : 'Could not reattach', session.lastResponse);
      reattachFailure = {
        message: kind === 'create'
          ? 'The agent did not start — the host did not answer.'
          : 'Could not reattach this chat — the host did not answer.',
        onRetry: retry
      };
      flushSync();
    },
    renewCorrelationId() { session.renewCorrelationId(); },
    onHeldDropped(count) { noteHeldDropped(session, count); }
  }, {
    // The chat's session, read at each use: the start in flight is the session's, not this mount's.
    get pendingStart() { return session.pendingStart; },
    set pendingStart(v) { session.pendingStart = v; },
    get replacedAttempts() { return session.replacedAttempts; },
    get keepOnHost() { return session.keepOnHost; },
    set agentMayRun(v: boolean) { session.agentMayRun = v; }
  });

  /** Starts the chat's agent, or goes on with the one it has. Returns the teardown. */
  function setup(sess: AiChatSession): () => void {
    // The session whose turn state a close forgets. Plain: a teardown reads pre-batch signals.
    let boundTurnKey: string | null = sess.sessionId ?? null;
    const unlistenStream = listenToAcpStream(sess, lifecycle);
    const unlistenPrompts = prompts.listen(lifecycle);

    const unsubCreated = lifecycle.on<{ sessionId: string; correlationId?: string; continued?: string; queues?: boolean; permission?: string }>('acp:created', (payload) => {
      // Binds only on the answer to the attempt in flight, once. Already bound: this is the answer
      // to a retried attach whose first answer arrived after all — binding again would re-record
      // the attachment and re-run the initial prompt. The recovered transcript this chat replaced
      // is closed in the same step this chat's own record is written below, so a reload never
      // restores both — unless the agent refused to resume it, when it is the only copy and stays. A chat nobody
      // had said anything in is no copy of anything: it always goes, and its agent with it.
      if (!lifecycle.bind(payload.correlationId, payload.sessionId, contextRestored(payload) === false && sess.init?.replacesUnused !== true)) {
        // Another window of this app attached to the same chat (or an attach of this one was answered twice). The record is
        // replayed over the one bridge they share, so this window is rebuilt from it too, up to its `acp:attached`. Taken for
        // news, the replay doubled every message, and its closing statement took down the question on screen here.
        if (payload.sessionId === sess.sessionId && lifecycle.followReplay(payload.sessionId)) flushSync(clearForReplay);
        return;
      }
      kept.permission = parseAcpPermission(payload.permission);
      if (payload.queues === true) kept.queueSupported = true;
      bindCreated(payload.sessionId);
      showContinued(sess, payload);
    });

    /**
     * The answer to this chat's own create or attach, once the lifecycle has bound it. Reached from
     * `acp:created`, and from a remount whose create was answered while it was unmounted.
     */
    function bindCreated(sessionId: string) {
      reattachFailure = null;
      // Tell the backend which desktop owns this agent, so a reload can reattach rather than
      // stranding a running agent nobody can reach. Same linkage inline PTYs record.
      //
      // Preserve the session's actual owner and host. A foreground change must not reroute
      // restore or shutdown to a different host.
      //
      // daemonInstanceId is the daemon that owns the agent, read the same way the PTY recorder
      // reads it (sessionManagerStore, populated from sm.connect). Restore compares it against the
      // daemon it then reaches: without it a daemon restart is indistinguishable from the agent
      // having exited, and the record is deleted instead of reported.
      if (chat.desktopId) {
        recordAgentAttachment(chat.desktopId, sessionId, 'acp', chat.command ?? '', chat.ownerProcessId, chat.sessionManagerId, chat.cwd);
      }
      // A session this page created has begun no turns (B11). Never on an attach: the `acp:created`
      // an attach synthesizes is not a snapshot — its baseline is `acp:attached`, after the replay.
      if (!chat.attachSessionId) agentTurns.created(sessionId);
      boundTurnKey = sessionId;

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = sessionId;
        sess.isConnected = true;
        sess.updateStatus('Connected', sess.lastResponse);

        // Not on a reattach: the prompt was sent to this agent when it was first opened, and its
        // reply is in the replayed transcript. Sending it again would ask the same question twice.
        if (chat.initialPrompt && !chat.attachSessionId && !sess.initialPromptSent) {
          sess.initialPromptSent = true;
          sess.isProcessing = true;
          sess.updateStatus('Thinking...', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'user',
            content: chat.initialPrompt,
            timestamp: new Date()
          }];
        }
      });
    }
    const unsubExited = lifecycle.on<{
      sessionId: string; correlationId?: string; command?: string | null; cwd?: string | null;
    } & ExitReport>('acp:exited', (payload) => {
      // By correlation too: an agent that dies during its handshake exits before this chat has
      // a session id, and matching on the id alone dropped the one event saying so.
      if (!sess.isOurReply(payload, chat.attachSessionId)) return;
      // A replayed exit is history the host restates in acp:attached; act on the live one.
      if (lifecycle.replaying) return;
      // During the handshake: the create is over, with nothing to close later.
      lifecycle.startFailed();
      // The agent is gone; its conversation is not. The record is KEPT: the journal reports an
      // exited chat whose transcript it kept (`transcriptKept`) and restore reopens it read-only,
      // or reports it exited and restore forgets it. Only the user's Close forgets here.
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        const duringStart = !sess.sessionId;
        markExited(sess, duringStart);
        if (duringStart || !endedForGood(payload)) return;
        sess.agentExit = {
          exitCode: reportedExitCode(payload),
          ...(payload.command ? { command: payload.command } : {}),
          ...(payload.cwd ? { cwd: payload.cwd } : {})
        };
        showEnded(sess.agentExit);
      });
    });

    function markExited(sess: AiChatSession, duringStart: boolean) {
      sess.isConnected = false;
      sess.agentMayRun = false;
      sess.isProcessing = false;
      // Nothing can answer it now; leaving it up invited a click into a dead session.
      kept.pendingPermission = null;
      kept.answeredPermissions = [];
      sess.pendingInputRequest = null;
      sess.updateStatus('Exited', sess.lastResponse);
      if (duringStart) {
        reattachFailure = null;
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: 'The agent exited before it finished starting. Check that the command runs on the host, and see the diagnostic log for its output.',
          timestamp: new Date()
        }];
      }
    }

    /**
     * The end of a replay, and the only trustworthy statement of what is live. Everything before
     * it was history; this sets the state history cannot: whether a turn is running now, and
     * which permission request (if any) is genuinely still waiting on the user.
     */
    const unsubAttached = lifecycle.on<{
      sessionId: string; correlationId?: string; exited?: boolean; busy?: boolean;
      pendingPermissionIds?: string[]; waitingOn?: string | null; recovered?: boolean;
      recoveredFromDaemonInstanceId?: string | null;
      command?: string | null; cwd?: string | null; agentSessionId?: string | null;
      resume?: unknown;
      turnState?: unknown;
      continuable?: unknown;
      permission?: string | null;
      queue?: unknown;
      turnFold?: unknown;
      terminals?: unknown;
      before?: unknown;
      ageMs?: unknown;
      now?: unknown;
    }>('acp:attached', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      lifecycle.endReplay();
      // The replay came first. Where it was too long for the window, that let go of its beginning, and what is in front starts there.
      const cut = sess.olderBefore;
      pageOpened(sess, { chat: 'acp', id: payload.sessionId, sessionManagerId: chat.sessionManagerId }, payload);
      if (cut !== null) sess.olderBefore = cut;
      if (payload.command) attachedCommand = payload.command;
      sess.stats.recordRead(payload.ageMs, payload.busy === true, typeof payload.now === 'string' ? Date.parse(payload.now) : undefined);
      // The level now, after the replay (whose acp:permissionLevel lines are history).
      // An ended chat has no level now; the last one replayed is what a Start over carries.
      kept.permission = parseAcpPermission(payload.permission)
        ?? (payload.recovered || payload.exited ? kept.permission : null);
      // The running turn's fold as it stands now; the ended turns' folds were in the replay.
      const runningFold = parseTurnFold(payload.turnFold);
      if (runningFold) sess.applyTurnFold(runningFold);
      // The prompt queue as the daemon holds it now. A host that sends none has none (an older daemon).
      applyAttachedQueue(kept.queueState, payload.queue);
      // Which of the agent's terminals are open now; one the replay left running that is not, ended unseen.
      // An agent that is gone (exited, or ended with a previous daemon) holds none.
      if (payload.terminals !== undefined || payload.exited || payload.recovered)
        flushSync(() => terminals.applySnapshot(payload.exited || payload.recovered ? [] : payload.terminals));
      // The attach's snapshot (B11), after the replay. None (a recovered conversation, an older
      // daemon): the turn is unresolved.
      agentTurns.apply(payload.sessionId, 'snapshot', readTurnState(payload) ?? null);
      const live = kept.replayedPermissions.filter((p) => payload.pendingPermissionIds?.includes(p.requestId));
      kept.replayedPermissions = [];
      flushSync(() => {
        kept.plan.release();
        if (payload.recovered || payload.exited) {
          // The transcript above was read back from a previous daemon's store, the agent having died
          // with that daemon, or the agent ended on this one. Read-only from here: say so once, where the input would be, and
          // offer the restart from the chat's resume record (kind `acp`: the agent's own session id,
          // which `session/load` resumes where the agent supports it — the daemon starts fresh
          // otherwise). No record (the agent had exited on its own) is Start over.
          const record = parseResumeRecord(payload.resume);
          // Claude that ran through an ACP adapter: the daemon no longer starts those, and its record is the
          // `/claude` chat that resumes the same conversation. The transcript here stays, read-only.
          const inClaude = chatInitFromRecord('claude', record, {
            ...((payload.cwd ?? chat.cwd) ? { cwd: payload.cwd ?? chat.cwd } : {})
          });
          if (inClaude) {
            recoveredNotice = {
              message: 'Saved record — this Claude chat ran through an ACP adapter, which BeagleTerm no longer '
                + 'starts. Continue in /claude resumes the same conversation in a /claude chat.',
              ...(chat.onContinueInClaude ? {
                onRestart: () => chat.onContinueInClaude?.(inClaude),
                restartLabel: 'Continue in /claude'
              } : {})
            };
            markExited(sess, false);
            return;
          }
          const resumes = showOver(payload.recovered
            ? 'Saved record from before restart — this agent ended when the background service restarted.'
            : 'This agent ended.', record, payload);
          autoResumeIfCutOff(payload.continuable, resumes);
          markExited(sess, false);
          return;
        }
        sess.isProcessing = !!payload.busy;
        if (!payload.busy) sess.messages = endStreaming(sess.messages);
        kept.pendingPermission = null;
        if (live.length > 0) {
          for (const prompt of live) kept.pendingPermission = prompt;
          sess.updateStatus('Permission requested...', sess.lastResponse);
          activity.noteAwaitingUser();
        } else {
          activity.noteUserResponded();
          sess.updateStatus(kept.signedOut ? SIGNED_OUT : payload.busy ? 'Responding...' : 'Ready', sess.lastResponse);
        }
        // The question on a card it waits on now; an older daemon says none.
        sess.pendingInputRequest = payload.waitingOn ? { question: payload.waitingOn } : null;
        if (payload.waitingOn) activity.noteAwaitingUser();
      });
    });
    const unsubDisplaced = lifecycle.on<{ sessionId: string }>('acp:displaced', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The agent is alive and now answers to another window; nothing here is forgotten or
      // closed. flushSync: state mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.agentMayRun = true;
        sess.isProcessing = false;
        // The question now belongs to the window that took the agent: an answer from here is
        // refused, and the refusal's handler left this chat stuck on "processing".
        kept.pendingPermission = null;
        kept.answeredPermissions = [];
        sess.pendingInputRequest = null;
        sess.updateStatus('Open in another window', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: DISPLACED_MESSAGE,
          timestamp: new Date()
        }];
      });
    });
    const unsubError = lifecycle.on<{ sessionId?: string | null; error: string; correlationId?: string; requestId?: string }>('acp:error', (payload) => {
      if (!sess.isOurReply(payload, chat.attachSessionId)) return;
      if (lifecycle.refusesAnotherAttempt(payload.correlationId)) return;
      const unbound = !sess.sessionId;
      let heldOffer: typeof reattachFailure = null;

      // A reattach that failed: the lifecycle reads the refusal — only the host's typed proof
      // ("session-gone") forgets the linkage; held by another window offers the takeover; anything
      // else is "could not verify", kept, reported and offered a retry. Matched by correlation as
      // well as by id: the error may name only the request it answers.
      if (chat.attachSessionId && unbound
          && (payload.sessionId === chat.attachSessionId || payload.correlationId === sess.correlationId)) {
        heldOffer = lifecycle.refuseAttach(payload as { code?: unknown; holderClientId?: unknown; error: string });
      } else if (unbound) {
        // The create itself was refused: nothing was created, so there is nothing to close later.
        lifecycle.startFailed();
      }

      // The answer to the prompt the user just dismissed did not land. Put the question back —
      // re-answerable, or dismissable if the request is gone for good — instead of letting it
      // vanish while the agent may still be blocked on it.
      const failedAnswer = prompts.takeRefused(payload.requestId);

      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        if (failedAnswer) prompts.askAgain(failedAnswer, payload.error);
        // A failed permission answer leaves the agent blocked on the question the chat just
        // dismissed; the message says so, and the turn is still running. So is one the host says
        // is running (a setting the agent refused meanwhile); a turn that failed ends with its idle.
        sess.isProcessing = !!payload.requestId || (sess.isConnected && agentTurns.stateOf(sess.sessionId!)?.running === true);
        if (unbound) {
          // The create or attach itself failed: there is no agent behind this panel.
          sess.isConnected = false;
          reattachFailure = heldOffer;
        }
        sess.updateStatus(
          failedAnswer || kept.pendingPermission ? 'Permission requested...' : heldOffer?.actionLabel ? 'Open in another window' : 'Error',
          sess.lastResponse);
        sess.reading(pointOfNotification(payload, false), () => systemNote(sess, payload.error));
      });
    });

    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Only
    // while this chat is still to be created: once bound, the replaced one is closed, or, when the agent
    // refused to go on with it, left alone.
    const restartOf = sess.init?.restartOf;
    lifecycle.setSuperseded(!sess.sessionId && !chat.attachSessionId && typeof restartOf === 'string' && restartOf
      ? restartOf : null);

    if (sess.sessionId) {
      lifecycle.adopt(sess.sessionId);
      if (sess.agentExit) showEnded(sess.agentExit);
      // Already bound. setup() re-runs whenever this component remounts (a reactive prop shifts,
      // a reconnect re-renders the overlay), and the handlers above have just been re-registered,
      // which is all a live session needs — with what the agent sent while no chat was mounted,
      // which the lifecycle held and hands to them below.
      //
      // Emphatically NOT a second acp:attach: attach replays the agent's ENTIRE transcript, and
      // replaying it into a chat that already holds those messages merges the replay with the
      // live stream — every token arrives twice ("**KeyKey features features**"). `acp:create`
      // was guarded against re-running from the start; `acp:attach` was not, and it is the more
      // damaging of the two because the daemon answers it with a whole conversation.
    } else if (sess.pendingStart?.kind === 'answered') {
      // This chat's create was answered while it was unmounted: the agent is running and already
      // recorded on the desktop (recordUnmountedBinding). Bind it now — never create again.
      const { resumeRefused, ...answer } = sess.pendingStart;
      if (sess.init?.replacesUnused === true) sess.pendingStart = answer;
      const sessionId = lifecycle.takeAnswered();
      if (sessionId) {
        bindCreated(sessionId);
        // The answer itself is gone with the unmounted chat; what it said about the resume is not.
        if (resumeRefused) showContinued(sess, { contextRestored: false });
      }
    } else if (lifecycle.resumePending()) {
      // Remounted while this chat's own create or attach is still out: wait for ITS answer.
      // Sending it again started a second agent that nothing would ever close.
    } else if (chat.attachSessionId) {
      lifecycle.attach(chat.attachSessionId);
    } else {
      lifecycle.create();
    }
    // What arrived for this chat's session while it was unmounted (a desktop switch), in order,
    // through the handlers above — once. The agent ran on; its output must not leave a hole.
    lifecycle.deliverHeld();

    // The link dropped: nothing held is the daemon's answer any more.
    const unsubTurnLink = onConnectionChange((change) => {
      if (change.status === 'disconnected' && sess.sessionId) agentTurns.invalidate(sess.sessionId);
    });

    return () => {
      unlistenStream();
      unlistenPrompts();
      unsubCreated();
      unsubExited();
      unsubAttached();
      unsubDisplaced();
      unsubError();
      unsubTurnLink();

      // Close the AGENT only when the chat itself was closed — never on an incidental unmount (a
      // re-render, a page teardown), which is what made a running agent disappear on reload.
      // `sess.closing`, not `!sess.active`: this teardown runs with every signal reverted to its
      // pre-batch value — see AiChatSession.closing. What a close ends — the bound agent (unless it
      // was closed to be restarted), an attach in flight, the agent an unanswered create turns
      // into, the recovered chat a restart replaced — is the lifecycle's to decide.
      if (sess.closing && boundTurnKey) agentTurns.forget(boundTurnKey);
      lifecycle.teardown(sess.closing);
    };
  }

  return {
    setup,
    openConversation,
    /** What the host says this session runs, for a chat brought back without its command. */
    get attachedCommand() { return attachedCommand; },
    get reattachFailure() { return reattachFailure; },
    get recoveredNotice() { return recoveredNotice; },
    /** The signed-out card's Retry; undefined where nothing can restart the chat. */
    get retrySignIn() { return retrySignIn; }
  };
}
