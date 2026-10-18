<script lang="ts">
  import { tick, flushSync } from 'svelte';
  import { send, on } from '$lib/stores/messages';
  import {
    createAttemptHolder, startPendingAttempt, provesSessionGone,
    heldElsewhereHolder, takeoverOffer, DISPLACED_MESSAGE
  } from '$lib/stores/agent-attempt';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';
  import { closeAgentSession, reportUnconfirmedStartClose } from '$lib/stores/agent-close';
  import { modelHistoryStore } from '$lib/stores/model-history.svelte';
  import type {
    CopilotDeltaPayload,
    CopilotIdlePayload,
    CopilotCreatedPayload,
    CopilotErrorPayload,
    CopilotToolStartPayload,
    CopilotToolCompletePayload,
    CopilotReasoningPayload,
    CopilotCompactionStartPayload,
    CopilotCompactionCompletePayload,
    CopilotInputRequestPayload,
    CopilotModelsPayload,
    CopilotPermissionRequestPayload,
    CopilotPermissionResolvedPayload
  } from '$lib/types';

  interface Props {
    session: AiChatSession;
    initialPrompt?: string;
    model?: string;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Forwarded to AiChat, which owns the panel state ring and
     * escalates to the desktop tab when the agent stops and needs the user. Also recorded with
     * the session so a reload knows which desktop to bring the chat back on.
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
     * A surviving server-side session to REATTACH to instead of starting a new one. Set by the
     * restore path; the agent is already running and mid-conversation, and the host replays what
     * it produced while the GUI was away — same contract as AcpChat's attachSessionId.
     */
    attachSessionId?: string;
    /** The SDK session to resume — a restart of a recovered chat (the daemon names SDK sessions by our id). */
    resumeSessionId?: string;
    /** Reopens this chat from the overlay stack with what a restart should carry. */
    onRestart?: (init: { model?: string; resumeSessionId?: string }) => void;
    /**
     * How the agent's tool calls are decided. Unset (the default) asks the user for each one;
     * `'approveAll'` is the deliberate opt-out that lets every tool run unasked, and is sent only
     * when a caller sets it explicitly.
     */
    permissionMode?: 'ask' | 'approveAll';
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, initialPrompt, model, sessionManagerId, desktopId, ownerProcessId, attachSessionId,
        resumeSessionId, onRestart, permissionMode, onClose, onBackground, onInsertCommand }: Props = $props();

  type PermissionDecision = 'approve' | 'deny' | 'cancel';
  interface CopilotPermissionPrompt {
    requestId: string;
    title: string;
    detail?: string | null;
    intention?: string | null;
    /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
    failure?: string;
  }

  /**
   * Tool calls the agent is waiting on the user to decide, oldest first; the card shows the head.
   * The SDK can ask more than one at a time (parallel tool calls). Each answer names its own
   * request id, so a click can only ever decide the request it was shown for.
   */
  let pendingPermissions = $state<CopilotPermissionPrompt[]>([]);
  const pendingPermission = $derived(pendingPermissions[0] ?? null);

  /**
   * The prompt the user last answered, until the host confirms it. When the answer is reported
   * undelivered (a `copilot:error` carrying its `requestId`) this puts the card back. Plain.
   */
  let answeredPermission: CopilotPermissionPrompt | null = null;

  // The details are this component's; the FACT that the agent is blocked on the user belongs on
  // the shared session, where the ring and the overlay tabs read it — see AcpChat.
  $effect(() => {
    session.providerNeedsInput = pendingPermissions.length > 0;
  });

  function toPrompt(p: CopilotPermissionRequestPayload): CopilotPermissionPrompt {
    return { requestId: p.requestId, title: p.title || 'Copilot requests permission', detail: p.detail, intention: p.intention };
  }

  function dropPermission(requestId: string) {
    pendingPermissions = pendingPermissions.filter((p) => p.requestId !== requestId);
  }

  function clearPermissions() {
    pendingPermissions = [];
    answeredPermission = null;
  }

  /** Drops a prompt whose answer could not be delivered, locally — see AcpChat.dismissPermission. */
  function dismissPermission() {
    if (pendingPermission) dropPermission(pendingPermission.requestId);
    answeredPermission = null;
  }

  function respondPermission(decision: PermissionDecision) {
    const current = pendingPermission;
    if (!current) return;
    if (!session.sessionId) {
      pendingPermissions = [{ ...current, failure: 'This chat is not connected to its agent.' }, ...pendingPermissions.slice(1)];
      return;
    }
    const { failure: _previous, ...prompt } = current;
    answeredPermission = prompt;
    // Plain send, as acp:permissionResponse: the GUI backend's reply carries `requestId`, which
    // rpc.ts reads as a correlation alias. A failure comes back as copilot:error naming the request.
    send('copilot:permissionResponse', { sessionId: session.sessionId, requestId: prompt.requestId, decision });
    dropPermission(prompt.requestId);
    // The turn that asked is still running — unless the user just stopped it.
    if (decision !== 'cancel') {
      session.isProcessing = true;
      session.updateStatus(pendingPermissions.length > 0 ? 'Permission requested...' : 'Responding...', session.lastResponse);
    }
  }

  const providerConfig: AiChatProviderConfig = {
    title: 'Copilot',
    icon: '\u2666',
    assistantLabel: 'Copilot',
    accentColor: 'accent-cyan',
    emptyStateText: 'Ask Copilot about PowerShell commands.',
  };

  let reasoningContent = $state('');
  let showReasoning = $state(false);
  let isCompacting = $state(false);
  let availableModels: { id: string; name: string }[] = $state([]);
  let selectedModel: string | null = $state(null);

  /**
   * Models this user has picked for Copilot before, most recent first — and only ones the
   * catalogue still offers, so the picker never presents a model that would fail on selection.
   */
  const recentModels = $derived(
    modelHistoryStore
      .get('copilot')
      .map((e) => availableModels.find((m) => m.id === e.id))
      .filter((m): m is { id: string; name: string } => m !== undefined)
      .slice(0, 5)
  );

  /** Records the choice before applying it — see ProviderModelSelect.choose for the same rule. */
  function selectModel(id: string) {
    if (!id || id === selectedModel) return;
    modelHistoryStore.record('copilot', id, availableModels.find((m) => m.id === id)?.name);
    selectedModel = id;
  }

  /**
   * Asks Copilot to abort its turn. Returns the request's correlation id, on whose silence the
   * shell waits for `copilot:idle` (AiChat's Stop). There used to be an `isAborting` latch here
   * that hid Stop until an idle cleared it — a host that never sent one left no Stop at all.
   */
  function abortResponse(): string | null {
    if (!session.sessionId) return null;
    const correlationId = crypto.randomUUID();
    send('copilot:abort', { sessionId: session.sessionId, correlationId });
    return correlationId;
  }

  /** The shell settled the turn without the agent: drop this provider's own turn state. */
  function onStopSettled() {
    answeredInput = null;
    clearPermissions();
    reasoningContent = '';
    isCompacting = false;
  }

  /** Silence budget for a reattach — see the same constant and reasoning in AcpChat. */
  const ATTACH_SILENCE_MS = 20_000;

  let reattachFailure = $state<{ message: string; onRetry: () => void; actionLabel?: string } | null>(null);

  /** See AcpChat: set when `copilot:attached` says the transcript is a previous daemon's. */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);
  /** Silence budget for a create — see CREATE_SILENCE_MS in AcpChat (a cold remote start is slow). */
  const CREATE_SILENCE_MS = 60_000;

  // One pending create-or-attach at a time. Beginning a new attempt disposes the old one, so a
  // retry cannot leave a deadline timer and its progress subscription behind.
  const attempts = createAttemptHolder();
  const settleAttach = () => attempts.settle();

  /**
   * True from an attach until the host's closing `copilot:attached`. Replayed events are HISTORY:
   * an `exited` in there says the session ended at some point, not that it is gone now, and
   * forgetting the desktop linkage on it erased a recovered chat the first time it was opened.
   * What is live is stated once, at the end.
   */
  let replaying = false;

  /**
   * The session a `copilot:attach` named, from the send until it binds or the host refuses it —
   * see AcpChat.attachingSessionId. A chat closed in that window closes this id directly.
   * Plain, not `$state`: read from the teardown.
   */
  let attachingSessionId: string | null = null;

  /**
   * Set when the user took the recovered notice's restart: this chat's teardown must then leave
   * the daemon's stored transcript and the desktop record alone, and the replacement closes them
   * once its own `copilot:created` has arrived. See AcpChat.restartRequested.
   */
  let restartRequested = false;

  /**
   * The recovered chat this one replaced (the overlay's `restartOf`), until it has been closed.
   * The replacement is created under a NEW id (the daemon resumes the SDK session of the old one
   * into it), so closing the old id only forgets its journal entry and stored transcript.
   */
  let supersededSessionId: string | null = null;

  function closeSuperseded() {
    if (!supersededSessionId) return;
    void closeAgentSession('copilot:close', supersededSessionId);
    supersededSessionId = null;
  }

  /**
   * Reattach: the session is already running on its host. The daemon answers with
   * `copilot:created` bound to this correlation id, then replays everything it produced while
   * detached. If it answers neither that nor `copilot:error`, the deadline (or the transport
   * link dropping) turns an eternal "Starting…" into a stated failure with a Retry — and never
   * into a forgotten attachment.
   */
  function sendAttach(sess: AiChatSession, sessionId: string, takeover?: string) {
    reattachFailure = null;
    replaying = true;
    attachingSessionId = sessionId;
    send('copilot:attach', {
      sessionId, correlationId: sess.correlationId, sessionManagerId,
      // Only ever the holder a refusal named, after the user chose to displace it.
      ...(takeover ? { takeover } : {})
    });
    attempts.begin({
      correlationId: sess.correlationId,
      timeoutMs: ATTACH_SILENCE_MS,
      onSilence: () => {
        settleAttach();
        replaying = false;
        flushSync(() => {
          sess.updateStatus('Could not reattach', sess.lastResponse);
          reattachFailure = {
            message: 'Could not reattach this chat — the host did not answer.',
            // A fresh id per attempt: the abandoned attempt's late answer (the daemon serialises
            // attaches, so its whole replay still arrives) must not bind this one — see AcpChat.
            onRetry: () => { sess.renewCorrelationId(); sendAttach(sess, sessionId); }
          };
        });
      }
    });
  }

  /**
   * The correlation id of a create that has not been answered (created, refused, or the bridge
   * failed). See the same field in AcpChat: a chat closed in that window has no session id to
   * close yet. Plain, not `$state`: it is read from the teardown.
   */
  let pendingCreateId: string | null = null;

  /**
   * Outlives the component, on purpose and narrowly: closes the one session an abandoned create
   * turns into, matched on that create's correlation id alone, and gone once the create is
   * answered either way, goes silent, or the link drops. See AcpChat.closeWhenCreated.
   */
  function closeWhenCreated(correlationId: string) {
    let dispose = () => {};
    const unsubCreated = on<CopilotCreatedPayload & { correlationId?: string }>('copilot:created', (payload) => {
      if (payload.correlationId !== correlationId) return;
      dispose();
      // Confirmed or reported like any other close (agent-close).
      void closeAgentSession('copilot:close', payload.sessionId);
    });
    const failed = (payload: { correlationId?: string }) => {
      if (payload.correlationId === correlationId) dispose();
    };
    const unsubError = on<{ correlationId?: string }>('copilot:error', failed);
    const unsubBridgeFailed = on<{ correlationId?: string }>('copilot:bridgeFailed', failed);
    const disposeAttempt = startPendingAttempt({
      correlationId, timeoutMs: CREATE_SILENCE_MS, onSilence: () => {
        dispose();
        // Neither created nor refused: a session may be running that nothing will close. Say so.
        reportUnconfirmedStartClose('Copilot');
      }
    });
    dispose = () => {
      unsubCreated();
      unsubError();
      unsubBridgeFailed();
      disposeAttempt();
    };
  }

  /** A create that is neither answered nor refused must end in a stated failure, not "Starting…". */
  function sendCreate(sess: AiChatSession) {
    reattachFailure = null;
    pendingCreateId = sess.correlationId;
    send('copilot:create', {
      initialPrompt,
      model: selectedModel || model,
      correlationId: sess.correlationId,
      sessionManagerId,
      resumeSessionId,
      // Absent means ask — the host's default. Never defaulted to the unrestricted mode here.
      ...(permissionMode ? { permissionMode } : {}),
    });
    attempts.begin({
      correlationId: sess.correlationId,
      timeoutMs: CREATE_SILENCE_MS,
      onSilence: () => {
        settleAttach();
        flushSync(() => {
          sess.updateStatus('Could not start', sess.lastResponse);
          reattachFailure = {
            message: 'Copilot did not start — the host did not answer.',
            // Fresh id, so the abandoned attempt's late `created` cannot bind this chat.
            onRetry: () => { sess.renewCorrelationId(); sendCreate(sess); }
          };
        });
      }
    });
  }

  /**
   * "Run locally instead" after the bridge failed. The bridge failure settled the create's
   * attempt, so this is a create of its own and gets the same deadline: a fallback that is
   * neither created nor refused must end in a stated failure with a Retry, not "Starting…".
   */
  function sendLocalFallback(sess: AiChatSession) {
    reattachFailure = null;
    sess.bridgeFailure = null;
    // A create again: a close before its answer must still find it.
    pendingCreateId = sess.correlationId;
    // From here the chat runs on the in-GUI client, so its catalogue is this machine's.
    modelsHost = undefined;
    send('copilot:listModels', {});
    send('ai:localFallback', {
      provider: 'copilot',
      correlationId: sess.correlationId,
      initialPrompt,
      model: selectedModel || model,
      // The local agent belongs to the same session the remote one failed for; the
      // backend resolves its working directory from this and has no other way to know it.
      sessionManagerId,
      ...(permissionMode ? { permissionMode } : {}),
    });
    attempts.begin({
      correlationId: sess.correlationId,
      timeoutMs: CREATE_SILENCE_MS,
      onSilence: () => {
        settleAttach();
        flushSync(() => {
          sess.updateStatus('Could not start', sess.lastResponse);
          reattachFailure = {
            message: 'Copilot did not start locally — no answer came back.',
            // Fresh id, so the abandoned attempt's late `created` cannot bind this chat.
            onRetry: () => { sess.renewCorrelationId(); sendLocalFallback(sess); }
          };
        });
      }
    });
  }

  /**
   * The session id this component bound, kept outside the store: `close()` clears the store's
   * id together with `init`, so the cleanup below could never see it — and never sent
   * `copilot:close`. Same fix as AcpChat.
   */
  let boundSessionId: string | null = null;

  /**
   * Whose model catalogue this chat shows: its session manager's host, or undefined for the
   * in-GUI client (no session, or after "Run locally instead"). Plain — only handlers read it.
   */
  let modelsHost: string | undefined;

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    if (sess.sessionId) boundSessionId = sess.sessionId;
    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Only
    // while this chat is still to be created: once bound, the replaced one is already closed.
    const restartOf = sess.init?.restartOf;
    supersededSessionId = !sess.sessionId && !attachSessionId && typeof restartOf === 'string' && restartOf
      ? restartOf : null;
    const unsubCreated = on<CopilotCreatedPayload & { correlationId?: string }>('copilot:created', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      if (sess.sessionId) return;
      settleAttach();
      pendingCreateId = null;
      attachingSessionId = null;
      reattachFailure = null;
      boundSessionId = payload.sessionId;
      // The session exists — resumed, or fresh after a refused resume. Only now is the recovered
      // transcript this chat replaced no longer the one copy of the conversation; its record
      // goes in the same step this chat's own is written below. See AcpChat.
      closeSuperseded();
      // Tell the backend which desktop owns this chat, so a reload can reattach rather than
      // stranding a running session nobody can reach — the same linkage AcpChat records.
      // Preserve the actual owner and host for restore and shutdown.
      // daemonInstanceId: the owning daemon, read as the PTY recorder reads it — see AcpChat.
      if (desktopId) {
        recordAgentAttachment(desktopId, payload.sessionId, 'copilot', selectedModel || model || '', ownerProcessId, sessionManagerId);
      }

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = payload.sessionId;
        sess.isConnected = true;
        sess.updateStatus('Connected', sess.lastResponse);

        // Not on a reattach: the prompt was sent to this session when it was first opened, and
        // its reply is in the replayed transcript. Sending it again would ask the same question
        // twice.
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
    });

    const unsubDelta = on<CopilotDeltaPayload>('copilot:delta', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The user stopped this turn and was told so: its late output must not revive it.
      if (sess.turnAbandoned) return;

      // flushSync: streamed Copilot tokens mutate sess.messages from a WS handler — paint live.
      flushSync(() => {
        // Output means a turn is running, whatever this chat believed — see AcpChat's delta.
        sess.isProcessing = true;
        helpers.setActiveTool(null);
        sess.updateStatus('Responding...', sess.lastResponse);
        const existingIdx = sess.messages.findIndex(m => m.role === 'assistant' && m.isStreaming);

        if (existingIdx >= 0) {
          sess.messages[existingIdx].content += payload.content;
        } else {
          sess.messages.push({
            id: crypto.randomUUID(),
            role: 'assistant',
            content: payload.content,
            timestamp: new Date(),
            isStreaming: true
          });
        }
      });
    });

    const unsubIdle = on<CopilotIdlePayload>('copilot:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // A stopped turn the agent has now ended itself: nothing of it is left to ignore.
      sess.endAbandonedTurn();

      // flushSync: finalizes streaming state from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // The turn is over, so a question it asked can no longer be answered. Left set, the
        // prompt stayed in the composer and the ring stayed on needs-input for a session that
        // was merely idle (`blockedOnUser` reads this).
        sess.pendingInputRequest = null;
        answeredInput = null;
        // A finished turn holds no tool waiting to run (the host releases any as it ends).
        clearPermissions();
        reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m =>
          m.isStreaming ? { ...m, isStreaming: false } : m
        );
      });
    });

    const unsubExited = on<{ sessionId: string }>('copilot:exited', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // A LIVE exit means the session is gone, so there is nothing left to restore: drop the
      // desktop linkage now rather than leaving a record a future reload would try (and fail) to
      // reattach. A REPLAYED exit is history — the closing `copilot:attached` says what is true
      // now, and reconciles the linkage there.
      if (!replaying) send('desktop:forgetAttachment', { id: payload.sessionId });
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // Nothing can answer it now — see the idle handler.
        sess.pendingInputRequest = null;
        clearPermissions();
        sess.updateStatus('Exited', sess.lastResponse);
      });
    });

    /**
     * The daemon's closing statement after an attach replay — what is live NOW. A recovered
     * transcript replays exactly like a live one, so this is the only way the chat learns the
     * session it just watched is a previous daemon's record with no agent behind it.
     */
    const unsubAttached = on<{
      sessionId: string; exited?: boolean; recovered?: boolean;
      busy?: boolean; pendingInput?: boolean; agentSessionId?: string | null;
      pendingPermissions?: CopilotPermissionRequestPayload[];
    }>('copilot:attached', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      replaying = false;
      if (!payload.recovered && !payload.exited) {
        // Live after all. A replayed `exited` (an earlier turn's agent, say) may have marked the
        // chat disconnected on its way past; the snapshot is the authority — for the turn as
        // well: the replay is history, so whether an answer is being written or a question is
        // waiting NOW is what the host says here, not what the last replayed event implied.
        const busy = !!payload.busy;
        const awaitingInput = !!payload.pendingInput && !!sess.pendingInputRequest;
        // The tool calls still waiting, from the host — never from the replay, which re-sent
        // every request this chat ever raised, answered or not. Presented, never answered.
        const waiting = (payload.pendingPermissions ?? []).map(toPrompt);
        flushSync(() => {
          sess.isConnected = true;
          sess.isProcessing = busy || waiting.length > 0;
          if (!busy) {
            helpers.setActiveTool(null);
            sess.messages = sess.messages.map(m => m.isStreaming ? { ...m, isStreaming: false } : m);
          }
          if (!awaitingInput) sess.pendingInputRequest = null;
          pendingPermissions = waiting;
          answeredPermission = null;
          sess.updateStatus(
            waiting.length > 0 ? 'Permission requested...'
              : awaitingInput ? 'Waiting for input...' : busy ? 'Responding...' : 'Ready', sess.lastResponse);
        });
        return;
      }
      // Reconcile the linkage from the snapshot. An exited agent with no transcript to reopen is
      // the same as a live exit (nothing left to restore); a recovered chat is KEPT — closing it
      // is what retires the record, and forgetting here made it vanish on the next reload.
      if (payload.exited && !payload.recovered) {
        send('desktop:forgetAttachment', { id: payload.sessionId });
      }
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        if (payload.recovered) {
          // The SDK keeps its state on disk, past the daemon, under ITS id — which the host
          // reports. It equals ours until the chat has been resumed once: the resumed chat is a
          // new session here over the original SDK conversation. An older daemon reports none,
          // and its sessions were always created under our id.
          const resume = payload.agentSessionId ?? boundSessionId ?? sess.sessionId ?? undefined;
          recoveredNotice = {
            message: 'Recovered transcript — this session ended when the session daemon restarted. '
              + 'Resume asks Copilot to continue this conversation.',
            ...(onRestart ? {
              onRestart: () => {
                restartRequested = true;
                onRestart({ model: selectedModel || model, resumeSessionId: resume });
              },
              restartLabel: 'Resume'
            } : {})
          };
        }
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // A replayed input request is history with no agent behind it.
        sess.pendingInputRequest = null;
        clearPermissions();
        sess.updateStatus(payload.recovered ? 'Recovered (read-only)' : 'Exited', sess.lastResponse);
      });
    });

    const unsubDisplaced = on<{ sessionId: string }>('copilot:displaced', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The session is alive and now answers to another window; nothing here is forgotten or
      // closed. flushSync: state mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        sess.pendingInputRequest = null;
        // Still waiting on the host — for the window that now holds the chat to answer.
        clearPermissions();
        sess.updateStatus('Open in another window', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: DISPLACED_MESSAGE,
          timestamp: new Date()
        }];
      });
    });

    const unsubError = on<CopilotErrorPayload & { correlationId?: string; requestId?: string; code?: string; holderClientId?: string }>('copilot:error', (payload) => {
      // A permission answer that did not land: the agent is still blocked on that tool call, so
      // its card comes back with the failure — the turn is not over and nothing else changes.
      if (payload.requestId && answeredPermission?.requestId === payload.requestId
          && payload.sessionId === sess.sessionId) {
        const failed = answeredPermission;
        answeredPermission = null;
        flushSync(() => {
          pendingPermissions = [{ ...failed, failure: payload.error },
            ...pendingPermissions.filter((p) => p.requestId !== failed.requestId)];
          sess.isProcessing = true;
          sess.updateStatus('Permission requested...', sess.lastResponse);
        });
        return;
      }
      // The refusal sent for a stopped turn's request found it already released: nothing to say.
      if (payload.requestId && sess.turnAbandoned && payload.sessionId === sess.sessionId) return;
      if (!sess.isOurReply(payload, attachSessionId)) return;
      const unboundAttach = !!attachSessionId && !sess.sessionId && payload.sessionId === attachSessionId;
      settleAttach();
      // The create itself was refused: nothing was created, so there is nothing to close later.
      if (!sess.sessionId) pendingCreateId = null;
      if (unboundAttach) replaying = false;

      if (unboundAttach) {
        // Refused: the GUI dropped its route to the session, so a close could not reach it.
        attachingSessionId = null;
        if (provesSessionGone(payload)) {
          // The host PROVED it holds no such session (a typed code, not an error string): drop
          // the desktop linkage so the next reload does not try it again.
          send('desktop:forgetAttachment', { id: attachSessionId });
        } else if (heldElsewhereHolder(payload)) {
          // Alive, in another window: the linkage stays and the takeover is the user's to choose.
          const sessionId = attachSessionId!;
          const holder = heldElsewhereHolder(payload)!;
          reattachFailure = takeoverOffer(() => { sess.renewCorrelationId(); sendAttach(sess, sessionId, holder); });
        } else if (sessionManagerId) {
          // Any other failure is "could not verify" — a bridge not yet registered, a transport
          // blip. The linkage is KEPT; the loss is reported with a retry instead.
          const sessionId = attachSessionId!;
          const retry = () => { sess.renewCorrelationId(); sendAttach(sess, sessionId); };
          reattachFailure = { message: payload.error, onRetry: retry };
          interruptions.report({
            sessionManagerId,
            sessionIds: [sessionId],
            reason: 'unverified',
            what: '/copilot agent chat',
            detail: payload.error,
            retry
          });
        }
      }

      // The answer to an input request did not land: the agent is still waiting on the question,
      // so put it back where the user can answer it again.
      const failedAnswer = payload.correlationId && answeredInput?.correlationId === payload.correlationId
        ? answeredInput.request : null;
      if (failedAnswer) answeredInput = null;

      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool(null);
        if (failedAnswer) {
          sess.pendingInputRequest = failedAnswer;
          // Still mid-turn, blocked on the user: Stop stays available as the other way out.
          sess.isProcessing = true;
          sess.updateStatus('Waiting for input...', sess.lastResponse);
        } else {
          sess.isProcessing = false;
          sess.updateStatus('Error', sess.lastResponse);
        }
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: payload.error,
          timestamp: new Date()
        }];
      });
    });

    const unsubToolStart = on<CopilotToolStartPayload>('copilot:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool({ name: payload.toolName, args: summarizeToolArgs(payload.args) });
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = on<CopilotToolCompletePayload>('copilot:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubReasoning = on<CopilotReasoningPayload>('copilot:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        reasoningContent += payload.content;
      });
    });

    const unsubCompactionStart = on<CopilotCompactionStartPayload>('copilot:compactionStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = true;
        sess.updateStatus('Compacting context...', sess.lastResponse);
      });
    });

    const unsubCompactionComplete = on<CopilotCompactionCompletePayload>('copilot:compactionComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = false;
        sess.updateStatus(sess.isProcessing ? 'Responding...' : 'Ready', sess.lastResponse);
      });
    });

    const unsubInputRequest = on<CopilotInputRequestPayload>('copilot:inputRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // Asked by a turn the user stopped: not raised. The abort was sent; the next prompt the
      // user types is delivered as the answer if the agent is in fact still waiting (the service
      // resolves a pending request with the next input).
      if (sess.turnAbandoned) return;
      // flushSync: input-request prompt + message mutated from a WS handler — paint now.
      flushSync(() => {
        sess.pendingInputRequest = { question: payload.question };
        sess.updateStatus('Waiting for input...', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system',
          content: payload.question,
          timestamp: new Date()
        }];
      });
      tick().then(() => {
        /* input focus is handled by AiChat's onMount */
      });
    });

    /**
     * A tool the agent wants to run. Shown, never answered on the user's behalf: during an attach
     * replay this is HISTORY (the closing `copilot:attached` lists what is still waiting), and for
     * a turn the user stopped it is refused, never approved.
     */
    const unsubPermission = on<CopilotPermissionRequestPayload>('copilot:permissionRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
      if (replaying) return;
      if (sess.turnAbandoned) {
        send('copilot:permissionResponse', { sessionId: payload.sessionId, requestId: payload.requestId, decision: 'deny' });
        return;
      }
      if (pendingPermissions.some((p) => p.requestId === payload.requestId)) return;
      // flushSync: permission prompt + status mutated from a WS handler — paint now.
      flushSync(() => {
        pendingPermissions = [...pendingPermissions, toPrompt(payload)];
        sess.isProcessing = true;
        sess.updateStatus('Permission requested...', sess.lastResponse);
      });
    });

    // Decided — here, in another window that held the chat, or released by the host as the
    // session ended. Clearing is always safe; it never decides anything.
    const unsubPermissionResolved = on<CopilotPermissionResolvedPayload>('copilot:permissionResolved', (payload) => {
      if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
      if (answeredPermission?.requestId === payload.requestId) answeredPermission = null;
      if (!pendingPermissions.some((p) => p.requestId === payload.requestId)) return;
      flushSync(() => dropPermission(payload.requestId));
    });

    const unsubModels = on<CopilotModelsPayload & { sessionManagerId?: string }>('copilot:models', (payload) => {
      // The reply echoes the session manager it was asked about (absent for the in-GUI client),
      // and the bus is a broadcast: without this two chats on different hosts each took whichever
      // catalogue arrived last.
      if ((payload.sessionManagerId || undefined) !== modelsHost) return;
      // flushSync: model list mutated from a WS handler — paint now.
      flushSync(() => {
        availableModels = payload.models;
      });
    });

    const unsubBridgeFailed = on<{ correlationId?: string; provider?: string; reason?: string }>('copilot:bridgeFailed', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      settleAttach();
      pendingCreateId = null;
      // flushSync: bridge-failure fallback UI mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        sess.updateStatus('Bridge unavailable', sess.lastResponse);
        sess.bridgeFailure = { provider: payload.provider ?? 'copilot', reason: payload.reason ?? 'Remote bridge unavailable' };
      });
    });

    // The catalogue of the host this chat RUNS on. Sent bare, the backend could only answer from
    // the GUI machine's own Copilot login, so a WSL/SSH chat offered models its host's account
    // may not have. Omitted, not null, when the chat has no session manager — that is the request
    // the in-GUI fallback answers.
    modelsHost = sessionManagerId || undefined;
    const listModelsRequest = modelsHost ? { sessionManagerId: modelsHost } : {};

    if (sess.sessionId) {
      // Already bound — see the same guard in AcpChat. setup() re-runs on any remount, and a
      // second copilot:attach would replay the whole transcript into a chat that already holds
      // it, doubling every token. Re-registering the handlers above is all a live session needs.
      send('copilot:listModels', listModelsRequest);
    } else if (attachSessionId) {
      sendAttach(sess, attachSessionId);
      send('copilot:listModels', listModelsRequest);
    } else {
      sendCreate(sess);
      send('copilot:listModels', listModelsRequest);
    }

    return () => {
      settleAttach();
      unsubCreated();
      unsubDelta();
      unsubIdle();
      unsubExited();
      unsubAttached();
      unsubError();
      unsubDisplaced();
      unsubToolStart();
      unsubToolComplete();
      unsubReasoning();
      unsubCompactionStart();
      unsubCompactionComplete();
      unsubInputRequest();
      unsubPermission();
      unsubPermissionResolved();
      unsubModels();
      unsubBridgeFailed();

      // Close the SESSION only when the chat itself was closed — `close()` clears `init`, so an
      // inactive session here means the user (or a removed desktop) ended it. An unmount with
      // the session still active is incidental (a re-render, a page teardown), and killing the
      // session there is what makes a running chat disappear on reload. Detached is the resting
      // state; the host detaches on its own when the connection drops. Same guard as
      // AcpChat.svelte — see .claude/rules/cleanup-on-destroy.md.
      // `sess.closing`, not `!sess.active`: teardown sees pre-batch signal values, so `active`
      // is still true here — see AiChatSession.closing.
      const closing = boundSessionId ?? sess.sessionId;
      if (closing && sess.closing) {
        if (restartRequested) {
          // Closed to be restarted, not discarded: the stored transcript and the desktop record
          // stay until the replacement's own session exists (`closeSuperseded`). See AcpChat.
        } else {
          // The record is forgotten by the close's answer, never alongside it — see agent-close.
          void closeAgentSession('copilot:close', closing);
        }
      } else if (attachingSessionId && sess.closing) {
        // Closed while its reattach was still in flight: never bound, but the id is known, so
        // it is closed directly — see the same branch in AcpChat.
        void closeAgentSession('copilot:close', attachingSessionId);
      } else if (pendingCreateId && sess.closing) {
        // Closed before `copilot:created` came back — see the same branch in AcpChat. Only on a
        // CLOSE: an unmount that leaves the session open is followed by a remount that binds
        // this same create's answer.
        closeWhenCreated(pendingCreateId);
      }

      // The user closed this chat (not: it was unmounted) before its session ever came up. The
      // recovered chat it replaced goes with it — closing is the act that discards a transcript.
      if (sess.closing) closeSuperseded();
    };
  }

  /**
   * The input request the user just answered, and the correlation id of the `copilot:input` that
   * carried the answer. The question is cleared on send; if the backend reports that very input
   * failed (a `copilot:error` echoing its correlation id), this puts the question back so the user
   * can answer again — it used to vanish while the agent stayed blocked on it. Plain: handlers only.
   */
  let answeredInput: { request: { question: string }; correlationId: string } | null = null;

  function handleSendMessage(sess: AiChatSession, content: string) {
    const correlationId = crypto.randomUUID();
    if (sess.pendingInputRequest !== null) {
      answeredInput = { request: sess.pendingInputRequest, correlationId };
      sess.pendingInputRequest = null;
    } else {
      answeredInput = null;
    }
    // The correlation id is echoed on a failure, which is how that failure is tied to THIS send.
    send('copilot:input', { sessionId: sess.sessionId, content, correlationId });
  }

  const inputEnabled = $derived(session.pendingInputRequest !== null);

  const processingPlaceholder = $derived(
    session.pendingInputRequest
      ? `Answer: ${session.pendingInputRequest.question}`
      : 'Waiting for response...'
  );
</script>

<AiChat
  {session}
  {reattachFailure}
  {recoveredNotice}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  onAbortRequest={abortResponse}
  {onStopSettled}
  inputEnabledDuringProcessing={inputEnabled}
  {processingPlaceholder}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerExtra()}
    {#if availableModels.length > 1}
      <!-- Recent models first, then the rest. Copilot's catalogue is long enough that the two
           or three a user actually works with are otherwise re-found by reading every time. -->
      <select
        class="model-select"
        value={selectedModel ?? ''}
        onchange={(e) => selectModel((e.currentTarget as HTMLSelectElement).value)}
        disabled={session.isProcessing}
      >
        {#if recentModels.length > 0}
          <optgroup label="Recent">
            {#each recentModels as m (m.id)}
              <option value={m.id}>{m.name}</option>
            {/each}
          </optgroup>
          <optgroup label="All models">
            {#each availableModels as m (m.id)}
              <option value={m.id}>{m.name}</option>
            {/each}
          </optgroup>
        {:else}
          {#each availableModels as m (m.id)}
            <option value={m.id}>{m.name}</option>
          {/each}
        {/if}
      </select>
    {/if}
  {/snippet}

  {#snippet messagesExtra()}
    {#if reasoningContent && showReasoning}
      <div class="reasoning-block">
        <div class="reasoning-content">{reasoningContent}</div>
      </div>
    {/if}

    {#if isCompacting}
      <div class="compaction-indicator">
        <span class="spinner small"></span>
        Compacting conversation context...
      </div>
    {/if}
  {/snippet}

  {#snippet belowMessages()}
    {#if reasoningContent}
      <button type="button" class="reasoning-toggle" onclick={() => showReasoning = !showReasoning}>
        {showReasoning ? 'Hide' : 'Show'} reasoning
      </button>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if pendingPermission}
      <div class="copilot-permission" data-testid="copilot-permission">
        <div class="copilot-permission-card">
          <div class="copilot-permission-title">
            {pendingPermission.title}
            {#if pendingPermissions.length > 1}
              <span class="copilot-permission-more">(+{pendingPermissions.length - 1} more waiting)</span>
            {/if}
          </div>
          {#if pendingPermission.intention}
            <div class="copilot-permission-intention">{pendingPermission.intention}</div>
          {/if}
          {#if pendingPermission.detail}
            <pre class="copilot-permission-detail" data-testid="copilot-permission-detail">{pendingPermission.detail}</pre>
          {/if}
          {#if pendingPermission.failure}
            <div class="copilot-permission-failure" role="alert" data-testid="copilot-permission-failure">
              Your answer was not delivered: {pendingPermission.failure}
            </div>
          {/if}
          <div class="copilot-permission-options">
            <button type="button" class="copilot-option-btn" data-testid="copilot-permission-approve"
              onclick={() => respondPermission('approve')}>Allow</button>
            <button type="button" class="copilot-option-btn deny" data-testid="copilot-permission-deny"
              onclick={() => respondPermission('deny')}>Deny</button>
            <button type="button" class="copilot-option-btn cancel" data-testid="copilot-permission-cancel"
              title="Refuse this tool and stop the response"
              onclick={() => respondPermission('cancel')}>Deny and stop</button>
            {#if pendingPermission.failure}
              <button type="button" class="copilot-option-btn cancel" data-testid="copilot-permission-dismiss"
                title="Close this prompt without answering"
                onclick={dismissPermission}>Dismiss</button>
            {/if}
          </div>
        </div>
      </div>
    {/if}
    {#if session.bridgeFailure}
      <div class="bridge-failure-bar">
        <button
          class="local-fallback-btn"
          onclick={() => sendLocalFallback(session)}
        >Run locally instead?</button>
      </div>
    {/if}
  {/snippet}
</AiChat>

<style>
  .model-select {
    padding: 2px 6px;
    font-size: 0.75em;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-family: var(--font-mono);
    cursor: pointer;
  }

  .model-select:disabled {
    opacity: 0.5;
    cursor: not-allowed;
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
    transition: all 0.15s;
  }

  .reasoning-toggle:hover {
    background: color-mix(in srgb, var(--category-accent) 25%, var(--bg-secondary));
  }

  .reasoning-block {
    align-self: flex-start;
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: color-mix(in srgb, var(--category-accent) 10%, var(--bg-secondary));
    border: 1px solid color-mix(in srgb, var(--category-accent) 25%, var(--border-color));
    border-radius: 8px;
    animation: fadeIn 0.2s ease-out;
  }

  @keyframes fadeIn {
    from { opacity: 0; transform: translateY(8px); }
    to { opacity: 1; transform: translateY(0); }
  }

  .reasoning-content {
    font-size: 0.8em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
    font-style: italic;
  }

  .compaction-indicator {
    align-self: center;
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-md);
    font-size: 0.8em;
    color: var(--intent-warning);
    animation: fadeIn 0.2s ease-out;
  }

  .spinner.small {
    width: 12px;
    height: 12px;
    border-width: 1.5px;
    border-color: color-mix(in srgb, var(--intent-warning) 30%, transparent);
    border-top-color: var(--intent-warning);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to { transform: rotate(360deg); }
  }

  .copilot-permission {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
  .copilot-permission-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; min-width: 0; }
  .copilot-permission-title { font-size: 0.85em; color: var(--fg-secondary); }
  .copilot-permission-more { color: var(--fg-muted); margin-left: var(--spacing-xs); }
  .copilot-permission-intention { font-size: 0.8em; color: var(--fg-muted); }
  .copilot-permission-detail {
    margin: 0;
    max-height: 10em;
    overflow: auto;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-family: var(--font-mono);
    font-size: 0.8em;
    white-space: pre-wrap;
    word-break: break-all;
  }
  .copilot-permission-options { display: flex; flex-wrap: wrap; gap: var(--spacing-sm); }
  .copilot-option-btn {
    padding: 6px 14px;
    background-color: var(--intent-success, var(--accent-green));
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
  }
  .copilot-option-btn.deny,
  .copilot-option-btn.cancel { background-color: var(--bg-tertiary); color: var(--fg-secondary); }
  .copilot-option-btn:hover { filter: brightness(1.1); }
  .copilot-permission-failure { font-size: 0.8em; color: var(--intent-error); }

  .bridge-failure-bar {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }

  .local-fallback-btn {
    padding: 6px 16px;
    background-color: var(--intent-warning);
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.85em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .local-fallback-btn:hover {
    background-color: color-mix(in srgb, var(--intent-warning) 85%, white);
  }
</style>
