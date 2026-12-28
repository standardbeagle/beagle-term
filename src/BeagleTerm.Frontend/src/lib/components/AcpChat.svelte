<script lang="ts">
  import { flushSync, untrack } from 'svelte';
  import AcpSettingControls from './AcpSettingControls.svelte';
  import AcpPermissionControl from './AcpPermissionControl.svelte';
  import { acpPermissionFields, parseAcpPermission, ACP_PERMISSION_WORDS, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import AcpActivity from './AcpActivity.svelte';
  import AcpSignInCard from './AcpSignInCard.svelte';
  import { readSignIn } from '$lib/utils/acp-sign-in';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import AcpQuestionCard from './AcpQuestionCard.svelte';
  import { readElicitation } from '$lib/utils/acp-elicitation';
  import { acpChatStateOf, type AcpConfigOption, type AcpPermissionOption } from '$lib/stores/acp-chat-state.svelte';
  import { contextRestored, continuedPrompt, freshConversationNotice, shouldAutoResume } from '$lib/utils/auto-resume';
  import { acpMcpFacts } from '$lib/stores/acp-mcp-preferences.svelte';
  import { mcpWithheldNotice } from '$lib/utils/acp-mcp-notice';
  import { autoContinueFields } from '$lib/stores/auto-continue.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { notDeliveredWord, notSentAway } from '$lib/stores/given-list.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { send, onConnectionChange } from '$lib/stores/messages';
  import { agentTurns, readTurnState } from '$lib/stores/agent-turns.svelte';
  import { DISPLACED_MESSAGE } from '$lib/stores/agent-attempt';
  import { createAgentChatLifecycle, watchCreateOn } from '$lib/stores/agent-chat-lifecycle';
  import { recordAcpUsage, recordAcpTurnUsage } from '$lib/utils/acp-usage';
  import { openedWith } from '$lib/stores/user-open';
  import { noteCompaction, readAcpCompaction } from '$lib/utils/chat-compaction';
  import { userChunkText, withUserChunk } from '$lib/utils/acp-user-chunk';
  import AiChat from '$lib/components/AiChat.svelte';
  import { putBackUnsent } from '$lib/utils/put-back-unsent';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import { acpAgent, agentFace } from '$lib/utils/dock-identity';
  import { noteHeldDropped, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';
  import { closeAgentSession } from '$lib/stores/agent-close';
  import { parseResumeRecord } from '$lib/utils/process-resume';
  import { chatInitFromRecord, chatRestart } from '$lib/stores/resume-records';
  import type { AiChatInit } from '$lib/stores/ai-chat.svelte';
  import ChatQueue from '$lib/components/ai/ChatQueue.svelte';
  import type { ChatQueueOp } from '$lib/stores/chat-queue';
  import { applyAttachedQueue, applyQueueNotification, runQueueOp } from '$lib/stores/chat-queue-state.svelte';
  import { parseTurnFold, type ChatTurnFoldRow } from '$lib/stores/chat-turn-fold';
  import type { AcpTerminalState } from '$lib/stores/acp-terminals.svelte';
  import AcpTerminalBlock from './AcpTerminalBlock.svelte';

  interface Props {
    session: AiChatSession;
    /**
     * CLI to attach the ACP pipe to, as typed after `/acp` (e.g. `opencode`). Undefined
     * falls back to BEAGLE_ACP_COMMAND and then the default agent. The backend adds the
     * CLI's ACP activation flags — see AcpAgentRegistry.
     */
    command?: string;
    initialPrompt?: string;
    /**
     * OPTIONAL override that starts the agent somewhere other than its session's own directory.
     * Leave unset for the normal case: the backend resolves the working directory from
     * `sessionManagerId` (see SessionScope), because only the host running the agent knows
     * where a session actually is — a GUI-side path is meaningless on an SSH or WSL host.
     * Setting this derives a side session rather than moving the parent.
     */
    cwd?: string;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Recorded with the session so a reload knows which desktop
     * to bring the agent back on — the same linkage inline PTYs use (desktop:recordAttachment).
     */
    desktopId?: string;
    /**
     * The desktop process this chat was opened from or restored against — the chat slot's owner.
     * Recorded with the session as the chat's owner, so a reload reattaches it to the same pane's
     * host. Undefined means the owner is unknown; the record is ownerless and restore adopts it
     * under the desktop's foreground process rather than guessing from the session manager.
     */
    ownerProcessId?: string;
    /**
     * A surviving server-side session to REATTACH to instead of starting a new agent. Set by the
     * restore path; the agent is already running and mid-conversation, and the host replays what
     * it produced while the GUI was away.
     */
    attachSessionId?: string;
    /**
     * The agent's own session id to resume (`session/load`) — a restart of a recovered chat.
     * Honoured only by agents that advertise it; the daemon starts fresh otherwise.
     */
    resumeAgentSessionId?: string;
    /**
     * A permission level the opener asked for (`chat open --permission`). The host decides.
     * `openedByCaller`: `chat open` opened it and the user was not asked, so the host never starts it at Allow all.
     */
    permission?: string;
    openedByCaller?: boolean;
    /** Reopens this chat from the overlay stack with the init the one resume path built (or a fresh start). */
    onRestart?: (init: AiChatInit) => void;
    /**
     * Opens a `/claude` chat with this init beside this one. A recovered chat that was Claude through an ACP adapter
     * (which BeagleTerm no longer starts) continues there: the daemon's resume record for it is a `/claude` one.
     */
    onContinueInClaude?: (init: AiChatInit) => void;
    onClose?: () => void;
    /** Ends the agent (Ctrl+C twice); the ✕ (onClose) only closes the view. */
    onEnd?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, command, initialPrompt, cwd, sessionManagerId, desktopId, ownerProcessId,
        attachSessionId, resumeAgentSessionId, permission, openedByCaller,
        onRestart, onContinueInClaude, onClose, onEnd, onBackground, onInsertCommand }: Props = $props();

  const agentLabel = $derived(command?.trim().split(/\s+/)[0] ?? '');
  /** What the host says this session runs (`acp:attached`), for a chat brought back without its command. */
  let attachedCommand = $state('');

  // The shared shell resolves the agent's relative paths, and opens "Terminal here", against this.
  $effect(() => { if (cwd && !session.agentCwd) session.agentCwd = cwd; });

  /*
   * A reconnect's re-verify found this chat's agent only as a recovered transcript (overlay-manager
   * applyAgentRestore): the daemon that ran it was replaced or restarted while this chat was open, and
   * nothing else tells an open chat so. A chat that still claims a live agent re-attaches; the daemon
   * answers `acp:attached {recovered}`, which marks it exited, takes down any permission prompt (an
   * answer to it reaches no agent) and offers Resume. The replay rebuilds the transcript, so what the
   * chat held is cleared first rather than doubled.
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
        kept.pendingPermission = null;
        kept.answeredPermission = null;
        session.isProcessing = false;
        session.messages = [];
        session.updateStatus('Reattaching...', session.lastResponse);
      });
      lifecycle.attach(id);
    });
  });

  // Name the agent in the header. Which CLI is on the other end of the pipe is the one thing
  // a user cannot otherwise tell — every ACP agent renders through this same panel.
  const agent = $derived(acpAgent(command || attachedCommand));
  const agentWord = $derived(command || attachedCommand ? agentFace(agent).label : '');
  const providerConfig: AiChatProviderConfig = $derived({
    title: agentWord ? `${agentWord} (ACP)` : 'Agent (ACP)',
    agent,
    assistantLabel: agentWord || 'Agent',
    emptyStateText: agentWord
      ? `Ask ${agentWord}.`
      : 'Ask the ACP agent (configure via BEAGLE_ACP_COMMAND).',
  });

  let showReasoning = $state(false);

  /**
   * What this chat knows about its agent beyond the transcript — the permission prompt, the tool
   * calls and plan, the agent's settings, its reasoning — kept on the SESSION, not here: a desktop
   * switch unmounts this component while the agent runs on, and the remount must find them where
   * it left them (see acp-chat-state.svelte.ts). The session prop never changes for a mounted chat
   * (the overlay keys it by slot), so this is read once.
   *
   * Settings (`kept.configOptions`) are what the agent reports about itself (opencode: model /
   * mode / effort), discovered at session/new and refreshed whenever the agent applies a change —
   * the agent stays the source of truth, so the UI never assumes a requested value took effect.
   */
  const kept = acpChatStateOf(untrack(() => session));

  // Live view of the agent's work, built from the raw acp:update stream.
  const activity = kept.activity;

  /** The running turn's fold, as the daemon last sent it: what the silence diagnostic names. */
  const latestCall = $derived.by(() => {
    const folds = Object.values(session.turnFolds);
    const running = folds.filter((f) => f.state === 'running').sort((x, y) => y.ordinal - x.ordinal)[0];
    return running?.latest ?? null;
  });

  /**
   * The commands the agent runs as BeagleTerm terminals (ACP client terminals), shown as live
   * terminal blocks in their tool calls. A running one is the chat working, turn or no turn.
   */
  const terminals = kept.terminals;
  $effect(() => {
    session.backgroundWork = terminals.runningCount;
  });

  /** The terminals of ours a call names. Any other id is the agent's own, with no process here to show. */
  function terminalsOf(row: ChatTurnFoldRow): AcpTerminalState[] {
    return (row.terminals ?? []).map((id) => terminals.get(id)).filter((t): t is AcpTerminalState => !!t);
  }

  /** The last `acp:update` was a `user_message_chunk`: the next one continues that message. */
  let lastUpdateWasUserChunk = false;

  /**
   * Asks the host for a new permission level. What the header shows changes only when the host says so
   * (`acp:permissionLevel`, or this reply); a refusal is said in the chat, where the user is looking.
   */
  async function setPermission(level: AcpPermissionLevel) {
    if (!session.sessionId) return;
    const outcome = await tryRequest<{ level?: string }>('acp:setPermission', {
      sessionId: session.sessionId, level, sessionManagerId
    });
    flushSync(() => {
      if (outcome.ok) {
        kept.permission = parseAcpPermission(outcome.value.level) ?? kept.permission;
      } else {
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(),
          content: `Permissions not changed: ${outcome.error.message}`
        }];
      }
    });
  }

  function setConfigOption(optionId: string, value: string) {
    if (!session.sessionId) return;
    send('acp:setConfigOption', { sessionId: session.sessionId, optionId, value });
  }

  /*
   * `kept.pendingPermission` is the prompt on screen. `kept.answeredPermission` is the prompt the
   * user last answered, until the turn moves on. The card is dismissed on the click, so when the
   * host reports that answer was not delivered (an `acp:error` carrying its `requestId`) this is
   * what puts the question back — it used to simply vanish, leaving the agent blocked behind a
   * panel that said "Responding...". Plain: only handlers read it.
   */

  // The prompt's details are this component's; the FACT that the agent is blocked on the user
  // belongs on the shared session, where the chat's own ring and the overlay's switcher tab
  // both read it (`session.blockedOnUser`). One write, here, so every path that sets or clears
  // the prompt is covered.
  //
  // A signed-out agent (D9) is blocked on the user just the same: nothing happens until they sign
  // in and press Retry, so the ring reads needs-input rather than ready.
  $effect(() => {
    // A signed-out session stays signed out (a Retry starts another), so its id names the ask, also after a reload.
    session.providerAskId = kept.pendingPermission?.requestId
      ?? (kept.signedOut && session.sessionId ? `signed-out:${session.sessionId}` : null);
    session.providerNeedsInput = kept.pendingPermission !== null || kept.signedOut !== null;
  });

  /**
   * The level a chat started in this one's place carries: the one this chat last had, so a Retry or Start over never
   * goes back to the flag its command was typed with. Allow all was the user's here, so only a lower level still
   * says a caller opened the chat.
   */
  function carriedPermission(): { permission?: string; openedByCaller?: boolean } {
    const level = kept.permission ?? permission;
    return {
      ...(level ? { permission: level } : {}),
      ...(openedByCaller && kept.permission !== 'allow-all' ? { openedByCaller: true } : {})
    };
  }

  /**
   * The signed-out card's Retry (D9): re-creates the session — a fresh agent process that reads the
   * login the user just made — through the overlay's restart, the same close-and-reopen a recovered
   * chat's Restart uses. The signed-out session is retired only once the new one exists. The prompt the
   * chat was opened with goes again: a signed-out agent never received it.
   */
  const retrySignIn = $derived(onRestart ? () => {
    lifecycle.requestRestart();
    onRestart({
      ...(command ? { command } : {}),
      ...(cwd ? { cwd } : {}),
      ...(initialPrompt ? { initialPrompt } : {}),
      ...chosenSettings(),
      ...carriedPermission()
    });
  } : undefined);

  /**
   * Asks the agent to cancel its turn. Returns the request's correlation id, on whose silence the
   * shell waits for the turn to end (AiChat's Stop); the agent's `acp:idle` is the confirmation.
   */
  function abortResponse(): string | null {
    if (!session.sessionId) return null;
    const correlationId = crypto.randomUUID();
    send('acp:abort', { sessionId: session.sessionId, correlationId });
    return correlationId;
  }

  /** The shell settled the turn without the agent: drop this provider's own turn state. */
  function onStopSettled() {
    kept.pendingPermission = null;
    kept.answeredPermission = null;
    kept.reasoningContent = '';
    activity.noteUserResponded();
  }

  /**
   * Drops a prompt whose answer could not be delivered, locally and without sending anything —
   * the way out when re-answering keeps failing (the request was already released, or the agent
   * is gone). If the agent is in fact still blocked, Stop releases it.
   */
  function dismissPermission() {
    kept.pendingPermission = null;
    kept.answeredPermission = null;
  }

  /** The user's answer to the agent's question (elicitation): rides the permission answer path. */
  function answerQuestion(action: 'accept' | 'decline', content?: Record<string, unknown>) {
    respondPermission(null, { action, ...(content ? { content } : {}) });
  }

  /** The standing answer being saved, so its button cannot be pressed twice. */
  let remembering = $state(false);

  /**
   * "Always allow this in this project" / "Always ask": the host makes the rule from the request it holds. Always allow
   * also answers the question, and only once the rule is saved — an answer that says "always" and was not kept would ask
   * again next time with no word about why.
   */
  async function remember(requestId: string, answer: 'allow' | 'ask') {
    if (!session.sessionId || remembering) return;
    remembering = true;
    const outcome = await tryRequest('acp:reviewRule', {
      // Not `requestId`: the request layer writes its own id under that name.
      sessionId: session.sessionId, permissionId: requestId, answer, sessionManagerId
    });
    flushSync(() => {
      remembering = false;
      if (!outcome.ok) {
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(), content: `Not remembered: ${outcome.error.message}`
        }];
        return;
      }
      if (answer === 'ask') {
        if (kept.lastAllowed?.requestId === requestId) kept.lastAllowed = null;
        session.messages = [...session.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(),
          content: 'BeagleTerm will always ask about this in this project. Change it in Settings › Shell.'
        }];
      }
    });
    if (!outcome.ok || answer !== 'allow' || kept.pendingPermission?.requestId !== requestId) return;
    const allow = kept.pendingPermission.options.find((o) => o.kind === 'allow_once') ?? kept.pendingPermission.options.find((o) => /^allow/.test(o.optionId));
    if (allow) respondPermission(allow.optionId);
  }

  /** Set while the chat's computer is away. A retired session is not that: its computer answers, on a new server. */
  function awayWord(): string | null {
    const sm = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
    return sm?.connectionKey && sm.connectionKey !== 'local' && sm.state !== 'connected' && sm.state !== 'retired' ? notSentAway(hostLabelOf(sm.connectionKey)) : null;
  }

  function respondPermission(optionId: string | null, answer?: { action: string; content?: Record<string, unknown> }) {
    if (!kept.pendingPermission) return;
    if (!session.sessionId) {
      // Nothing to deliver it to. Say so on the card instead of leaving a dead button.
      kept.pendingPermission = { ...kept.pendingPermission, failure: 'This chat is not connected to its agent.' };
      return;
    }
    const away = awayWord();
    if (away) {
      // Never kept for later: what the agent asks for may be another thing by then. What was filled in stays on the card.
      kept.pendingPermission = { ...kept.pendingPermission, failure: away };
      return;
    }
    const { failure: _previous, ...prompt } = kept.pendingPermission;
    kept.answeredPermission = answer?.content ? { ...prompt, draft: answer.content } : prompt;
    send('acp:permissionResponse', answer
      ? { sessionId: session.sessionId, requestId: prompt.requestId, answer }
      : optionId
        ? { sessionId: session.sessionId, requestId: prompt.requestId, optionId }
        : { sessionId: session.sessionId, requestId: prompt.requestId, cancelled: true });
    kept.pendingPermission = null;
    // The agent is unblocked as of now, so its silence clock starts here — not back when it
    // asked. Without this the wait the user just spent deciding would be reported as the
    // agent's own silence the instant they clicked.
    activity.noteUserResponded();
    // The turn that asked is still running; an idle chat that answered a prompt stayed on
    // "Ready" with the composer open while the agent went back to work.
    session.isProcessing = true;
    session.updateStatus('Responding...', session.lastResponse);
  }

  /*
   * `kept.lastReplayedPermission`: the last permission request seen in a replay. Replayed events
   * are HISTORY (see the lifecycle's `replaying`): the host says at the end of the replay
   * (`acp:attached`) whether this one is still open. Plain: handlers only.
   */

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

  /**
   * The session/update kinds that only occur inside a turn (ACP: agent_message_chunk,
   * agent_thought_chunk, tool_call, tool_call_update, plan). Everything else —
   * available_commands_update, current_mode_update, config_option_update, session_info_update —
   * is the agent describing itself, and says nothing about a turn.
   */
  const TURN_UPDATE_KINDS: ReadonlySet<string> = new Set([
    'agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update', 'plan'
  ]);

  /** Set when a start was neither confirmed nor refused, or refused — see AiChat's `reattachFailure`. */
  let reattachFailure = $state<{ message: string; onRetry: () => void; actionLabel?: string } | null>(null);

  /**
   * Set when `acp:attached` says the transcript came from a previous session daemon: the
   * conversation is on screen, the agent behind it is not. Rendered by AiChat as a standing
   * notice; Close is what retires the record (acp:close drops the journal entry and its file).
   */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);

  /** Resumed by itself once: a recovered chat a server replace cut off mid-turn (the daemon's verdict, auto-resume.ts). */
  let autoResumed = false;
  function autoResumeIfCutOff(continuable: unknown, resumes: boolean) {
    if (autoResumed || !shouldAutoResume(continuable, resumes) || !recoveredNotice?.onRestart) return;
    autoResumed = true;
    const resume = recoveredNotice.onRestart;
    console.info('[acp] resuming a chat the session server replace cut off, by itself');
    queueMicrotask(resume);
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
    return resumeAgentSessionId ? {} : { ...(typeof model === 'string' ? { model } : {}), ...(typeof effort === 'string' ? { effort } : {}) };
  }

  /**
   * Create / attach / bind / close — the machine all three agent chats share
   * (agent-chat-lifecycle.ts). This chat supplies only ACP's messages and payloads. Both go out
   * under the session's correlation id, which a retry renews, so the abandoned attempt's late
   * `acp:created` cannot bind the chat.
   */
  const lifecycle = createAgentChatLifecycle({
    label: 'the agent',
    what: '/acp agent chat',
    get sessionManagerId() { return sessionManagerId; },
    createSilenceMs: CREATE_SILENCE_MS,
    attachSilenceMs: ATTACH_SILENCE_MS,
    sendCreate() {
      reattachFailure = null;
      // A restart of a recovered chat takes over that chat's prompt queue (the daemon moves it).
      const adoptQueueOf = typeof session.init?.restartOf === 'string' && session.init.restartOf
        ? session.init.restartOf : undefined;
      send('acp:create', {
        command, initialPrompt, cwd, correlationId: session.correlationId, sessionManagerId,
        resumeAgentSessionId, ...(adoptQueueOf ? { adoptQueueOf } : {}),
        ...(resumeAgentSessionId ? autoContinueFields() : {}),
        ...acpPermissionFields(permission, openedByCaller),
        ...chosenSettings(),
        ...openedWith(session.init),
        // Settings → Add-ons, as facts: the daemon on the agent's host decides what is offered.
        mcp: acpMcpFacts()
      });
      return session.correlationId;
    },
    sendAttach(sessionId, takeover) {
      reattachFailure = null;
      kept.lastReplayedPermission = null;
      // The host answers every attach with the whole conversation. A retry goes out under a fresh id, so
      // only its own answer binds, and the slow first one's replay is not shown as well.
      send('acp:attach', {
        sessionId, correlationId: session.correlationId, sessionManagerId,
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
      if (desktopId) recordAgentAttachment(desktopId, sessionId, 'acp', command ?? '', ownerProcessId, sessionManagerId, cwd);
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

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    // The session whose turn state a close forgets. Plain: a teardown reads pre-batch signals.
    let boundTurnKey: string | null = sess.sessionId ?? null;
    const unsubCreated = lifecycle.on<{ sessionId: string; correlationId?: string; continued?: string; queues?: boolean; permission?: string }>('acp:created', (payload) => {
      // Binds only on the answer to the attempt in flight, once. Already bound: this is the answer
      // to a retried attach whose first answer arrived after all — binding again would re-record
      // the attachment and re-run the initial prompt. The recovered transcript this chat replaced
      // is closed in the same step this chat's own record is written below, so a reload never
      // restores both — unless the agent refused to resume it, when it is the only copy and stays.
      if (!lifecycle.bind(payload.correlationId, payload.sessionId, contextRestored(payload) === false)) return;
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
      if (desktopId) {
        recordAgentAttachment(desktopId, sessionId, 'acp', command ?? '', ownerProcessId, sessionManagerId, cwd);
      }
      // A session this page created has begun no turns (B11). Never on an attach: the `acp:created`
      // an attach synthesizes is not a snapshot — its baseline is `acp:attached`, after the replay.
      if (!attachSessionId) agentTurns.created(sessionId);
      boundTurnKey = sessionId;

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = sessionId;
        sess.isConnected = true;
        sess.updateStatus('Connected', sess.lastResponse);

        // Not on a reattach: the prompt was sent to this agent when it was first opened, and its
        // reply is in the replayed transcript. Sending it again would ask the same question twice.
        if (initialPrompt && !attachSessionId && !sess.initialPromptSent) {
          sess.initialPromptSent = true;
          sess.isProcessing = true;
          sess.updateStatus('Thinking...', sess.lastResponse);
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'user',
            content: initialPrompt,
            timestamp: new Date()
          }];
        }
      });
    }

    const unsubDelta = lifecycle.on<{ sessionId: string; content: string; segKey?: string | null }>('acp:delta', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      lastUpdateWasUserChunk = false;
      // The user stopped this turn and was told so: its late output must not revive it.
      if (sess.turnAbandoned) return;
      activity.noteActivity();
      // flushSync: streamed ACP tokens mutate sess.messages from a WS handler — paint live.
      flushSync(() => {
        // Output means a turn is running, whatever this chat believed: after a reattach to an
        // agent mid-answer nothing had set this, so the composer accepted a second prompt.
        sess.isProcessing = true;
        helpers.setActiveTool(null);
        sess.updateStatus('Responding...', sess.lastResponse);
        // The daemon names the turn's text segment the prose belongs to (`segKey`): a new segment —
        // prose after a tool call — is a new message, which the turn's fold can fold or leave in front.
        const segKey = typeof payload.segKey === 'string' ? payload.segKey : undefined;
        const existingIdx = sess.messages.findIndex(m => m.role === 'assistant' && m.isStreaming);
        if (existingIdx >= 0 && sess.messages[existingIdx].segKey === segKey) {
          sess.messages[existingIdx].content += payload.content;
        } else {
          sess.messages = [
            ...sess.messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m)),
            {
              id: crypto.randomUUID(),
              role: 'assistant',
              content: payload.content,
              timestamp: new Date(),
              isStreaming: true,
              ...(segKey ? { segKey } : {})
            }
          ];
        }
      });
    });

    const unsubReasoning = lifecycle.on<{ sessionId: string; content: string }>('acp:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      activity.noteActivity();
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        kept.reasoningContent += payload.content;
      });
    });

    // B11: the daemon announces every turn's beginning, and its end on the idle; both carry the
    // whole turn state. Replayed ones (before `acp:attached`) wait for that baseline and drop as older.
    const unsubTurnBegan = lifecycle.on<{ sessionId: string; turnState?: unknown }>('acp:turnBegan', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const state = readTurnState(payload);
      if (state) agentTurns.apply(payload.sessionId, 'began', state);
    });

    const unsubIdle = lifecycle.on<{ sessionId: string; turnState?: unknown }>('acp:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const turn = readTurnState(payload);
      if (turn) agentTurns.apply(payload.sessionId, 'ended', turn);
      // A stopped turn the agent has now ended itself: nothing of it is left to ignore.
      sess.endAbandonedTurn();
      // The turn is over: an answer from it can no longer fail in a way worth re-asking.
      kept.answeredPermission = null;
      // flushSync: finalizes streaming state + status from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // Nothing the finished turn asked can be answered now.
        kept.pendingPermission = null;
        // The turn is over, so any outstanding block is over with it. A stale flag would
        // otherwise suppress the silence warning for the whole of the NEXT turn.
        activity.noteUserResponded();
        kept.reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m => m.isStreaming ? { ...m, isStreaming: false } : m);
      });
    });

    const unsubExited = lifecycle.on<{ sessionId: string; correlationId?: string }>('acp:exited', (payload) => {
      // By correlation too: an agent that dies during its handshake exits before this chat has
      // a session id, and matching on the id alone dropped the one event saying so.
      if (!sess.isOurReply(payload, attachSessionId)) return;
      // A replayed exit is history the host restates in acp:attached; act on the live one.
      if (lifecycle.replaying) return;
      // During the handshake: the create is over, with nothing to close later.
      lifecycle.startFailed();
      // The agent is gone; its conversation is not. The record is KEPT: the journal reports an
      // exited chat whose transcript it kept (`transcriptKept`) and restore reopens it read-only,
      // or reports it exited and restore forgets it. Only the user's Close forgets here.
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        markExited(sess, helpers, !sess.sessionId);
      });
    });

    function markExited(sess: AiChatSession, helpers: AiChatHelpers, duringStart: boolean) {
      sess.isConnected = false;
      sess.agentMayRun = false;
      sess.isProcessing = false;
      helpers.setActiveTool(null);
      // Nothing can answer it now; leaving it up invited a click into a dead session.
      kept.pendingPermission = null;
      kept.answeredPermission = null;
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
      pendingPermissionIds?: string[]; recovered?: boolean;
      recoveredFromDaemonInstanceId?: string | null;
      command?: string | null; cwd?: string | null; agentSessionId?: string | null;
      resume?: unknown;
      turnState?: unknown;
      continuable?: unknown;
      permission?: string | null;
      queue?: unknown;
      turnFold?: unknown;
      terminals?: unknown;
    }>('acp:attached', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      lifecycle.endReplay();
      if (payload.command) attachedCommand = payload.command;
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
      const live = kept.lastReplayedPermission;
      kept.lastReplayedPermission = null;
      flushSync(() => {
        if (payload.recovered) {
          // The transcript above was read back from a previous daemon's store; the agent died
          // with that daemon. Read-only from here: say so once, where the input would be, and
          // offer the restart from the chat's resume record (kind `acp`: the agent's own session id,
          // which `session/load` resumes where the agent supports it — the daemon starts fresh
          // otherwise). No record (the agent had exited on its own) is Start over.
          const record = parseResumeRecord(payload.resume);
          // Claude that ran through an ACP adapter: the daemon no longer starts those, and its record is the
          // `/claude` chat that resumes the same conversation. The transcript here stays, read-only.
          const inClaude = chatInitFromRecord('claude', record, {
            ...((payload.cwd ?? cwd) ? { cwd: payload.cwd ?? cwd } : {})
          });
          if (inClaude) {
            recoveredNotice = {
              message: 'Saved record — this Claude chat ran through an ACP adapter, which BeagleTerm no longer '
                + 'starts. Continue in /claude resumes the same conversation in a /claude chat.',
              ...(onContinueInClaude ? {
                onRestart: () => onContinueInClaude(inClaude),
                restartLabel: 'Continue in /claude'
              } : {})
            };
            markExited(sess, helpers, false);
            return;
          }
          const restart = chatRestart('acp', record, {
            ...((payload.command ?? command) ? { command: payload.command ?? command } : {}),
            ...((payload.cwd ?? cwd) ? { cwd: payload.cwd ?? cwd } : {})
          });
          recoveredNotice = {
            message: 'Saved record from before restart — this agent ended when the background service restarted. '
              + (restart.resumes
                ? 'Resume asks the agent to continue this conversation.'
                : 'Close this chat to discard it, or Start over for a new conversation.'),
            ...(onRestart ? {
              onRestart: () => {
                lifecycle.requestRestart();
                onRestart({ ...restart.init, ...carriedPermission() });
              },
              restartLabel: restart.label
            } : {})
          };
          autoResumeIfCutOff(payload.continuable, restart.resumes);
          markExited(sess, helpers, false);
          return;
        }
        if (payload.exited) {
          markExited(sess, helpers, false);
          return;
        }
        sess.isProcessing = !!payload.busy;
        sess.messages = sess.messages.map(m => m.isStreaming && !payload.busy ? { ...m, isStreaming: false } : m);
        if (live && payload.pendingPermissionIds?.includes(live.requestId)) {
          kept.pendingPermission = live;
          sess.updateStatus('Permission requested...', sess.lastResponse);
          activity.noteAwaitingUser();
        } else {
          kept.pendingPermission = null;
          activity.noteUserResponded();
          sess.updateStatus(kept.signedOut ? 'Signed out' : payload.busy ? 'Responding...' : 'Ready', sess.lastResponse);
        }
      });
    });

    // The level changed — here, on the phone, or in another window. Replayed ones are history; acp:attached restates.
    const unsubPermissionLevel = lifecycle.on<{ sessionId: string; level?: string }>('acp:permissionLevel', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      flushSync(() => { kept.permission = parseAcpPermission(payload.level) ?? kept.permission; });
    });

    // A request the host approved at this chat's level. Recorded in the transcript — live and replayed alike, since
    // the host journals it — so an approval nobody clicked can still be read. If its prompt was on screen (the level
    // was raised while it waited), the prompt is answered: take it down.
    const unsubAutoApproved = lifecycle.on<{
      sessionId: string; requestId?: string; title?: string | null; optionName?: string | null; optionId?: string; level?: string;
      reason?: string | null; subject?: string | null;
    }>('acp:permissionAutoApproved', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const level = parseAcpPermission(payload.level);
      const what = payload.title?.trim() || 'a tool call';
      flushSync(() => {
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(), role: 'system', timestamp: new Date(),
          content: level === 'review' && payload.reason
            ? `Allowed by BeagleTerm: ${payload.reason} — ${payload.subject?.trim() || what}`
            : `Approved automatically (${level ? ACP_PERMISSION_WORDS[level].label : 'permission level'}): ${what}`
            + (payload.optionName ? ` — “${payload.optionName}”` : '')
        }];
        if (level === 'review' && payload.reason && payload.requestId && !lifecycle.replaying)
          kept.lastAllowed = { requestId: payload.requestId, reason: payload.reason, subject: payload.subject ?? null };
        if (kept.pendingPermission && kept.pendingPermission.requestId === payload.requestId) {
          kept.pendingPermission = null;
          activity.noteUserResponded();
          if (sess.isProcessing) sess.updateStatus('Responding...', sess.lastResponse);
        }
        if (kept.answeredPermission?.requestId === payload.requestId) kept.answeredPermission = null;
        if (kept.lastReplayedPermission?.requestId === payload.requestId) kept.lastReplayedPermission = null;
      });
    });

    // The daemon's prompt queue changed (design §6.1). `sent` is the prompt it just handed to the agent:
    // shown here as the user's message, the same moment a typed one would be.
    const unsubQueue = lifecycle.on<{ sessionId: string; queue?: unknown; sent?: unknown }>('acp:queue', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const announced = applyQueueNotification(kept.queueState, payload);
      const sent = lifecycle.replaying ? null : announced;
      if (sent) {
        sess.beginTurn();
        sess.messages = [...sess.messages, { id: sent.id, role: 'user', content: sent.text, timestamp: new Date() }];
        sess.isProcessing = true;
        sess.updateStatus('Thinking...', sess.lastResponse);
      }
      // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
      flushSync();
    });

    // A turn's work fold, reduced by the daemon (design §4.6): while it runs, on every call that starts or
    // changes; once more when it ends. A running one replayed is stale — acp:attached states the current one.
    const unsubTurnFold = lifecycle.on<{ sessionId: string; fold?: unknown }>('acp:turnFold', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const fold = parseTurnFold(payload.fold);
      if (!fold || (fold.state === 'running' && (lifecycle.replaying || sess.turnAbandoned))) return;
      sess.applyTurnFold(fold);
      // Mutated from a WS handler: paint now (rule flush-sync — mutate first, then an empty flushSync).
      flushSync();
    });

    // One of the agent's terminals started or ended (live, or replayed by an attach: its history is
    // what lets a block whose command ended while nobody watched say how it ended).
    const unsubTerminal = lifecycle.on<{ sessionId: string; terminalId?: string }>('acp:terminal', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: $state mutated in a WS handler — paint now.
      flushSync(() => terminals.apply(payload));
    });

    // D9: the daemon decided the agent is signed out (AcpSignIn) and named what to run. Replayed or
    // live alike — a signed-out session stays signed out, so the card is as true after a reload.
    const unsubSignedOut = lifecycle.on<{ sessionId: string }>('acp:signedOut', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const signIn = readSignIn(payload);
      if (!signIn) return;
      // flushSync: the card and status are $state mutated from a WS handler — paint now.
      flushSync(() => {
        kept.signedOut = signIn;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        sess.updateStatus('Signed out', sess.lastResponse);
      });
    });

    const unsubConfigOptions = lifecycle.on<{ sessionId: string; options: AcpConfigOption[]; skipsQuestions?: string | null }>(
      'acp:configOptions',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
        // flushSync: the picker is built from $state mutated in a WS handler — paint now.
        flushSync(() => {
          kept.configOptions = payload.options ?? [];
          kept.skipsQuestions = typeof payload.skipsQuestions === 'string' ? payload.skipsQuestions : null;
        });
      }
    );

    // Every session/update, raw. This is where a running tool call's status and streamed content
    // arrive — the information a spinner alone cannot convey.
    const unsubUpdate = lifecycle.on<{ sessionId: string; kind: string; update: Record<string, unknown> }>(
      'acp:update',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
        const continuesUserMessage = lastUpdateWasUserChunk;
        lastUpdateWasUserChunk = payload.kind === 'user_message_chunk';
        // The user's side of the conversation: replayed by the agent on session/load, and by the
        // host's transcript on a reattach. History, so it says nothing about a turn — but it ends
        // the reply before it, or every turn's reply ran into one message with no prompts between.
        if (payload.kind === 'user_message_chunk') {
          const text = userChunkText(payload.update);
          if (!text) return;
          activity.noteActivity();
          // flushSync: transcript mutated from a WS handler — paint now.
          flushSync(() => {
            sess.messages = withUserChunk(sess.messages, text, continuesUserMessage);
          });
          return;
        }
        // The agent's own account of the context window and the session's cost (ACP
        // `usage_update`): the stats strip's numbers, never a sign of work.
        if (payload.kind === 'usage_update') {
          recordAcpUsage(sess, payload.update ?? {});
          flushSync();
          return;
        }
        // One turn's token counts, from the agent's session/prompt result (the daemon forwards it
        // under this name: AcpService.TurnUsageKind). Added to the stats strip's totals.
        if (payload.kind === '_turn_usage') {
          recordAcpTurnUsage(sess, payload.update ?? {});
          flushSync();
          return;
        }
        // The agent compacting its context: one line in the transcript, started and then settled
        // (chat-compaction.ts). Not a sign of a turn — an agent may compact between turns.
        if (payload.kind === 'compaction_update') {
          const report = readAcpCompaction(payload.update ?? {});
          if (report) flushSync(() => noteCompaction(sess, report));
          return;
        }
        // The summary itself is the agent's working memory, not part of the conversation.
        if (payload.kind === 'compaction_summary_chunk') return;
        // A stopped turn's tool calls and text are dropped; the agent describing itself is not.
        if (sess.turnAbandoned && TURN_UPDATE_KINDS.has(payload.kind)) return;
        // Streamed tool output is output: the session's own silence clock (what the state ring
        // reads) advances with it, or a minute-long command shows "No output for a while" beside
        // a panel visibly printing its output.
        sess.noteActivity();
        // flushSync: activity state mutated from a WS handler — paint now.
        flushSync(() => {
          // Only a TURN's updates mean the agent is working. A real agent also reports its
          // available commands, current mode and config options right after session/new, with
          // no turn running and therefore no idle to follow — treating those as "processing"
          // left a freshly opened chat on "Waiting for response..." with a stalled ring, for
          // good. The mock sends nothing at startup, which is why only real agents showed it.
          if (TURN_UPDATE_KINDS.has(payload.kind)) sess.isProcessing = true;
          activity.apply(payload.kind, payload.update ?? {});
        });
      }
    );

    const unsubDisplaced = lifecycle.on<{ sessionId: string }>('acp:displaced', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The agent is alive and now answers to another window; nothing here is forgotten or
      // closed. flushSync: state mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.agentMayRun = true;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // The question now belongs to the window that took the agent: an answer from here is
        // refused, and the refusal's handler left this chat stuck on "processing".
        kept.pendingPermission = null;
        kept.answeredPermission = null;
        sess.updateStatus('Open in another window', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: DISPLACED_MESSAGE,
          timestamp: new Date()
        }];
      });
    });

    /*
     * The same chat on the user's phone (acp.watch): its prompt shows here as the user's message, and a question it
     * answered is put away here. Only a prompt with a promptId came from another window's composer: this chat's own
     * prompts carry none, and it has already shown them. One from the daemon's queue carries its queuedId, and is
     * shown here when the acp:queue that names it went out before this chat was attached.
     */
    const unsubPrompted = lifecycle.on<{
      sessionId: string; content?: string; promptId?: string | null; queuedId?: string | null
    }>('acp:prompted', (payload) => {
      const id = payload.promptId || payload.queuedId;
      if (payload.sessionId !== sess.sessionId || !id || typeof payload.content !== 'string') return;
      if (sess.messages.some((m) => m.id === id)) return;
      flushSync(() => {
        sess.isProcessing = true;
        sess.updateStatus('Thinking...', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id, role: 'user' as const, content: payload.content!, timestamp: new Date()
        }];
      });
    });
    const unsubResolved = lifecycle.on<{ sessionId: string; requestId?: string }>('acp:permissionResolved', (payload) => {
      if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
      // Answered: a refusal of this window's own answer that comes after this must not ask it again.
      if (kept.answeredPermission?.requestId === payload.requestId) kept.answeredPermission = null;
      if (kept.pendingPermission?.requestId !== payload.requestId) return;
      flushSync(() => {
        kept.pendingPermission = null;
        activity.noteUserResponded();
        sess.isProcessing = true;
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubError = lifecycle.on<{ sessionId?: string | null; error: string; correlationId?: string; requestId?: string }>('acp:error', (payload) => {
      if (!sess.isOurReply(payload, attachSessionId)) return;
      if (lifecycle.refusesAnotherAttempt(payload.correlationId)) return;
      const unbound = !sess.sessionId;
      let heldOffer: typeof reattachFailure = null;

      // A reattach that failed: the lifecycle reads the refusal — only the host's typed proof
      // ("session-gone") forgets the linkage; held by another window offers the takeover; anything
      // else is "could not verify", kept, reported and offered a retry. Matched by correlation as
      // well as by id: the error may name only the request it answers.
      if (attachSessionId && unbound
          && (payload.sessionId === attachSessionId || payload.correlationId === sess.correlationId)) {
        heldOffer = lifecycle.refuseAttach(payload as { code?: unknown; holderClientId?: unknown; error: string });
      } else if (unbound) {
        // The create itself was refused: nothing was created, so there is nothing to close later.
        lifecycle.startFailed();
      }

      // The answer to the prompt the user just dismissed did not land. Put the question back —
      // re-answerable, or dismissable if the request is gone for good — instead of letting it
      // vanish while the agent may still be blocked on it. Never over a question asked since: that one waits.
      const answered = payload.requestId && kept.answeredPermission?.requestId === payload.requestId
        ? kept.answeredPermission : null;
      if (answered) kept.answeredPermission = null;
      const failedAnswer = kept.pendingPermission ? null : answered;

      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        if (failedAnswer) {
          kept.pendingPermission = { ...failedAnswer, failure: awayWord() ?? payload.error };
          activity.noteAwaitingUser();
        }
        // A failed permission answer leaves the agent blocked on the question the chat just
        // dismissed; the message says so, and the turn is still running.
        sess.isProcessing = !!payload.requestId;
        helpers.setActiveTool(null);
        if (unbound) {
          // The create or attach itself failed: there is no agent behind this panel.
          sess.isConnected = false;
          reattachFailure = heldOffer;
        }
        sess.updateStatus(
          failedAnswer || kept.pendingPermission ? 'Permission requested...' : heldOffer?.actionLabel ? 'Open in another window' : 'Error',
          sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: payload.error,
          timestamp: new Date()
        }];
      });
    });

    const unsubToolStart = lifecycle.on<{ sessionId: string; toolCallId?: string; toolName: string; args: string }>('acp:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordToolStart(payload.toolName, payload.toolCallId);
      if (sess.turnAbandoned) { flushSync(); return; }
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      // The running call is shown by the turn's fold (the daemon's latest call), not a line of its own.
      flushSync(() => {
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = lifecycle.on<{ sessionId: string }>('acp:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordToolEnd();
      if (sess.turnAbandoned) { flushSync(); return; }
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubPermission = lifecycle.on<{ sessionId: string; request: string }>('acp:permissionRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      let req: {
        requestId?: string;
        kind?: string;
        elicitation?: unknown;
        review?: { reason?: unknown; risky?: unknown; canRemember?: unknown; subject?: unknown };
        options?: AcpPermissionOption[];
        toolCall?: { title?: string; kind?: string } | null;
      };
      try {
        req = JSON.parse(payload.request);
      } catch {
        req = {};
      }
      if (!req.requestId) {
        // A prompt this chat cannot answer is still a prompt the agent is blocked on. Say so
        // instead of showing nothing: the alternative was a spinner over a stalled agent.
        flushSync(() => {
          sess.messages = [...sess.messages, {
            id: crypto.randomUUID(),
            role: 'system' as const,
            content: 'The agent asked for permission in a form this chat could not read. Stop the response to release it.',
            timestamp: new Date()
          }];
          sess.updateStatus('Permission requested...', sess.lastResponse);
        });
        return;
      }
      // The agent asking a question (elicitation) arrives on this same path: it blocks the turn
      // the way a permission does, and is journaled, restated and released the same way.
      const elicitation = readElicitation(req);
      const prompt = {
        requestId: req.requestId,
        title: req.toolCall?.title ?? (elicitation ? elicitation.message : 'The agent requests permission'),
        options: req.options ?? [],
        ...(elicitation ? { elicitation } : {}),
        ...(typeof req.review?.reason === 'string' ? { review: {
          reason: req.review.reason, risky: req.review.risky === true, canRemember: req.review.canRemember === true,
          subject: typeof req.review.subject === 'string' ? req.review.subject : null
        } } : {}),
      };
      // History: answered long ago, or released. The host says at the end of the replay whether
      // the last one is still open — see acp:attached.
      if (lifecycle.replaying) {
        kept.lastReplayedPermission = prompt;
        return;
      }
      // Asked by a turn the user stopped. Not shown — the chat said that turn is over — but
      // answered "cancelled", which is what ACP's cancel expects of the client: a request left
      // unanswered would keep the agent blocked inside the turn it was asked to abandon.
      if (sess.turnAbandoned) {
        send('acp:permissionResponse', { sessionId: payload.sessionId, requestId: prompt.requestId, cancelled: true });
        return;
      }
      {
        // flushSync: permission prompt + status mutated from a WS handler — paint now.
        flushSync(() => {
          kept.pendingPermission = prompt;
          sess.updateStatus(elicitation ? 'The agent is asking...' : 'Permission requested...', sess.lastResponse);
          // Stop the silence clock: from here the agent is waiting on the human, and anything
          // it "fails" to produce is the prompt's fault, not the agent's.
          activity.noteAwaitingUser();
          // Flash the tab (and the taskbar, if the window is not focused). The prompt lives
          // inside one desktop's overlay, so on any other tab it is invisible — the agent just
          // appears to have stopped.
        });
      }
    });

    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Only
    // while this chat is still to be created: once bound, the replaced one is closed, or, when the agent
    // refused to go on with it, left alone.
    const restartOf = sess.init?.restartOf;
    lifecycle.setSuperseded(!sess.sessionId && !attachSessionId && typeof restartOf === 'string' && restartOf
      ? restartOf : null);

    if (sess.sessionId) {
      lifecycle.adopt(sess.sessionId);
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
      const { resumeRefused } = sess.pendingStart;
      const sessionId = lifecycle.takeAnswered();
      if (sessionId) {
        bindCreated(sessionId);
        // The answer itself is gone with the unmounted chat; what it said about the resume is not.
        if (resumeRefused) showContinued(sess, { contextRestored: false });
      }
    } else if (lifecycle.resumePending()) {
      // Remounted while this chat's own create or attach is still out: wait for ITS answer.
      // Sending it again started a second agent that nothing would ever close.
    } else if (attachSessionId) {
      lifecycle.attach(attachSessionId);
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
      unsubTurnLink();
      unsubTurnBegan();
      unsubAttached();
      unsubCreated();
      unsubConfigOptions();
      unsubPermissionLevel();
      unsubAutoApproved();
      unsubQueue();
      unsubTurnFold();
      unsubTerminal();
      unsubSignedOut();
      unsubDelta();
      unsubReasoning();
      unsubIdle();
      unsubExited();
      unsubError();
      unsubDisplaced();
      unsubPrompted();
      unsubResolved();
      unsubUpdate();
      unsubToolStart();
      unsubToolComplete();
      unsubPermission();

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

  function handleSendMessage(sess: AiChatSession, content: string) {
    send('acp:input', { sessionId: sess.sessionId, content });
  }

  /** One op on the daemon's queue; its answer is the queue after it, or a refusal shown under the chips. */
  async function queueOp(op: ChatQueueOp): Promise<boolean> {
    const sessionId = session.sessionId;
    if (!sessionId) return false;
    return runQueueOp(kept.queueState, { kind: 'acp', sessionId }, op,
      () => session.sessionId ? { kind: 'acp', sessionId: session.sessionId } : null);
  }

  /** Enter while a turn runs (queue), or Ctrl+Enter (Interrupt & send). A refused one goes back in the composer. */
  async function handleQueueMessage(sess: AiChatSession, content: string, interrupt: boolean) {
    const ok = await queueOp({ op: interrupt ? 'interrupt' : 'add', text: content });
    if (!ok) putBackUnsent(sess, content);
  }
</script>

{#snippet foldRowTerminals(row: ChatTurnFoldRow)}
  {#each terminalsOf(row) as terminal (terminal.terminalId)}
    <AcpTerminalBlock {terminal} chatSessionId={session.sessionId} {sessionManagerId} />
  {/each}
{/snippet}

<AiChat
  foldRowDetail={{
    has: (row) => terminalsOf(row).length > 0,
    live: (row) => terminalsOf(row).some((t) => t.state === 'running'),
    view: foldRowTerminals
  }}
  slashCommands={activity.commands}
  {reattachFailure}
  {recoveredNotice}
  {session}
  promptCacheId={session.sessionId ? `acp-${session.sessionId}` : null}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  {sessionManagerId}
  onQueueMessage={kept.queueSupported ? handleQueueMessage : undefined}
  queuedCount={kept.queue.items.length}
  onAbortRequest={abortResponse}
  {onStopSettled}
  {onClose}
  {onEnd}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerExtra()}
    {#if activity.title}
      <!-- The agent's name for the conversation (session_info_update). -->
      <span class="acp-session-title" data-testid="acp-session-title" title={activity.title}>{activity.title}</span>
    {/if}
  {/snippet}

  {#snippet headerRightExtra()}
    <!-- How much the agent may do without asking: the host's level, Allow all badged while it holds. -->
    <AcpPermissionControl
      level={kept.permission}
      disabled={!session.isConnected}
      onchange={(level) => void setPermission(level)}
    />
    {#if kept.skipsQuestions}
      <!-- The level promises questions this mode of the agent's own does not ask. Said, because the level would mislead. -->
      <span class="acp-mode-warning" data-testid="acp-mode-warning"
        title="The agent is in its own mode “{kept.skipsQuestions}”, in which it acts without asking. BeagleTerm cannot ask about what the agent does not. Change Mode to have it ask.">
        Mode “{kept.skipsQuestions}” may not ask
      </span>
    {/if}

    <!-- The agent's own settings (model, mode, thinking, approval preset), as it reports them. -->
    <AcpSettingControls
      options={kept.configOptions}
      {agentLabel}
      disabled={!session.isConnected}
      onchange={setConfigOption}
    />

    <!-- Stop is the shell's (AiChat), with its confirmation deadline — see onAbortRequest. -->
  {/snippet}

  {#snippet belowMessages()}
    <!-- Session-level only: the plan and the silence warning. The tool calls are the turn's work
         fold, in the transcript above. -->
    <AcpActivity {activity} processing={session.isProcessing} {latestCall} />

    <ChatQueue queue={kept.queue} error={kept.queueError} onOp={(op) => { void queueOp(op); }} />

    {#if kept.lastAllowed && kept.permission === 'review'}
      <div class="acp-last-allowed" data-testid="acp-last-allowed">
        <span>Allowed by BeagleTerm: {kept.lastAllowed.reason}{kept.lastAllowed.subject ? ` — ${kept.lastAllowed.subject}` : ''}</span>
        <button type="button" class="acp-option-btn" data-testid="acp-review-always-ask" disabled={remembering}
          onclick={() => void remember(kept.lastAllowed!.requestId, 'ask')}>Always ask about this</button>
      </div>
    {/if}

    {#if kept.reasoningContent}
      <button type="button" class="reasoning-toggle" onclick={() => showReasoning = !showReasoning}>
        {showReasoning ? 'Hide' : 'Show'} reasoning
      </button>
    {/if}
  {/snippet}

  {#snippet messagesExtra()}
    {#if kept.reasoningContent && showReasoning}
      <div class="reasoning-block"><div class="reasoning-content">{kept.reasoningContent}</div></div>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if kept.signedOut}
      <AcpSignInCard signIn={kept.signedOut} onRetry={retrySignIn} />
    {/if}
    {#if kept.pendingPermission?.elicitation}
      <div class="acp-permission">
        {#key kept.pendingPermission.requestId}
          <AcpQuestionCard
            elicitation={kept.pendingPermission.elicitation}
            failure={kept.pendingPermission.failure}
            draft={kept.pendingPermission.draft}
            onAnswer={answerQuestion}
            onCancel={() => respondPermission(null)}
            onDismiss={dismissPermission}
          >
            {#snippet cost()}<AgentCacheNote agentId={`acp-${session.sessionId}`} />{/snippet}
          </AcpQuestionCard>
        {/key}
      </div>
    {:else if kept.pendingPermission}
      <div class="acp-permission">
        <div class="acp-permission-card">
          <div class="acp-permission-title">{kept.pendingPermission.review?.subject ?? kept.pendingPermission.title}</div>
          {#if kept.pendingPermission.review}
            <div class="acp-review-reason" class:risky={kept.pendingPermission.review.risky} data-testid="acp-review-reason">
              BeagleTerm asks because: <strong>{kept.pendingPermission.review.reason}</strong>
            </div>
          {/if}
          {#if kept.pendingPermission.failure}
            <!-- The last answer did not land. Answer again, or Dismiss to drop the card locally. -->
            <div class="acp-permission-failure" role="alert" data-testid="acp-permission-failure">
              {notDeliveredWord(kept.pendingPermission.failure)}
            </div>
          {/if}
          <div class="acp-permission-options">
            {#each kept.pendingPermission.options as opt (opt.optionId)}
              <button type="button" class="acp-option-btn" onclick={() => respondPermission(opt.optionId)}>
                {opt.name ?? opt.optionId}
              </button>
            {/each}
            {#if kept.pendingPermission.review?.canRemember}
              <button type="button" class="acp-option-btn" data-testid="acp-review-always" disabled={remembering}
                title="Allow exactly this, in this project, without asking again"
                onclick={() => void remember(kept.pendingPermission!.requestId, 'allow')}>Always allow in this project</button>
            {/if}
            <button type="button" class="acp-option-btn cancel" onclick={() => respondPermission(null)}>
              Cancel
            </button>
            {#if kept.pendingPermission.failure}
              <button
                type="button"
                class="acp-option-btn dismiss"
                data-testid="acp-permission-dismiss"
                title="Close this prompt without answering"
                onclick={dismissPermission}
              >Dismiss</button>
            {/if}
          </div>
        </div>
      </div>
    {/if}
  {/snippet}
</AiChat>

<style>
  .acp-session-title {
    min-width: 0;
    max-width: 24ch;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-muted);
    font-size: 0.85em;
  }

  .reasoning-toggle {
    padding: 4px 12px;
    margin: 0 var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 15%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 30%, var(--border-color));
    border-radius: 4px;
    color: var(--category-accent);
    font-size: 0.75em;
    cursor: pointer;
    flex-shrink: 0;
  }

  .reasoning-block {
    align-self: flex-start;
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 10%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 25%, var(--border-color));
    border-radius: 8px;
  }
  .reasoning-content {
    font-size: 0.8em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
    font-style: italic;
  }

  .acp-mode-warning { font-size: 0.75rem; color: var(--intent-warning); white-space: nowrap; }
  .acp-permission {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
  .acp-permission-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; }
  /* A terminal's question names its folder and variables on lines of their own, and all of it is readable. */
  .acp-permission-title { font-size: 0.85em; color: var(--fg-secondary); white-space: pre-wrap; overflow-wrap: anywhere; max-height: 40vh; overflow-y: auto; }
  .acp-permission-options { display: flex; flex-wrap: wrap; gap: var(--spacing-sm); }
  .acp-option-btn {
    padding: 6px 14px;
    background-color: var(--intent-success, var(--accent-green));
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
  }
  .acp-option-btn.cancel,
  .acp-option-btn.dismiss { background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .acp-review-reason { font-size: 0.85em; padding: 0.35rem 0.5rem; border-left: 3px solid var(--border-color); background: var(--bg-tertiary); }
  .acp-review-reason.risky { border-left-color: var(--intent-warning); }
  .acp-last-allowed { display: flex; align-items: center; gap: var(--spacing-sm); font-size: 0.8em; color: var(--fg-secondary); padding: 0 var(--spacing-sm); }
  .acp-last-allowed span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .acp-permission-failure { font-size: 0.8em; color: var(--intent-error); }
  .acp-option-btn:hover { filter: brightness(1.1); }

</style>
