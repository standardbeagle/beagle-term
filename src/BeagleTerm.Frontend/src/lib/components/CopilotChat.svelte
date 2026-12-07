<script lang="ts">
  import { tick, flushSync, untrack } from 'svelte';
  import { send, on, onConnectionChange } from '$lib/stores/messages';
  import { agentTurns, readTurnState } from '$lib/stores/agent-turns.svelte';
  import { DISPLACED_MESSAGE } from '$lib/stores/agent-attempt';
  import { createAgentChatLifecycle, watchCreateOn } from '$lib/stores/agent-chat-lifecycle';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import { continuedPrompt, shouldAutoResume } from '$lib/utils/auto-resume';
  import { parseCopilotQuotas, type CopilotUsagePayload, type CopilotContextUsagePayload } from '$lib/utils/copilot-usage';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import { noteHeldDropped, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';
  import { closeAgentSession } from '$lib/stores/agent-close';
  import { parseResumeRecord } from '$lib/utils/process-resume';
  import { chatRestart } from '$lib/stores/resume-records';
  import type { AiChatInit } from '$lib/stores/ai-chat.svelte';
  import { modelHistoryStore } from '$lib/stores/model-history.svelte';
  import { copilotChatStateOf, type CopilotPermissionPrompt } from '$lib/stores/copilot-chat-state.svelte';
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
    /** The SDK session to resume — from the chat's `copilot` resume record (resume-records.ts). */
    resumeSessionId?: string;
    /** Reopens this chat from the overlay stack with the init the one resume path built (or a fresh start). */
    onRestart?: (init: AiChatInit) => void;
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

  /**
   * The tool calls the agent is waiting on (`kept.pendingPermissions`, oldest first, the card shows
   * the head) and the one last answered (`kept.answeredPermission`) — kept on the SESSION, not
   * here: a desktop switch unmounts the chat while the agent stays blocked. See copilot-chat-state.
   */
  const kept = copilotChatStateOf(untrack(() => session));
  const pendingPermission = $derived(kept.pendingPermissions[0] ?? null);

  // The details are this component's; the FACT that the agent is blocked on the user belongs on
  // the shared session, where the ring and the overlay tabs read it — see AcpChat.
  $effect(() => {
    session.providerNeedsInput = kept.pendingPermissions.length > 0;
  });

  function toPrompt(p: CopilotPermissionRequestPayload): CopilotPermissionPrompt {
    return { requestId: p.requestId, title: p.title || 'Copilot requests permission', detail: p.detail, intention: p.intention };
  }

  function dropPermission(requestId: string) {
    kept.pendingPermissions = kept.pendingPermissions.filter((p) => p.requestId !== requestId);
  }

  function clearPermissions() {
    kept.pendingPermissions = [];
    kept.answeredPermission = null;
  }

  /** Drops a prompt whose answer could not be delivered, locally — see AcpChat.dismissPermission. */
  function dismissPermission() {
    if (pendingPermission) dropPermission(pendingPermission.requestId);
    kept.answeredPermission = null;
  }

  function respondPermission(decision: PermissionDecision) {
    const current = pendingPermission;
    if (!current) return;
    if (!session.sessionId) {
      kept.pendingPermissions = [{ ...current, failure: 'This chat is not connected to its agent.' }, ...kept.pendingPermissions.slice(1)];
      return;
    }
    const { failure: _previous, ...prompt } = current;
    kept.answeredPermission = prompt;
    // Plain send, as acp:permissionResponse: the GUI backend's reply carries `requestId`, which
    // rpc.ts reads as a correlation alias. A failure comes back as copilot:error naming the request.
    send('copilot:permissionResponse', { sessionId: session.sessionId, requestId: prompt.requestId, decision });
    dropPermission(prompt.requestId);
    // The turn that asked is still running — unless the user just stopped it.
    if (decision !== 'cancel') {
      session.isProcessing = true;
      session.updateStatus(kept.pendingPermissions.length > 0 ? 'Permission requested...' : 'Responding...', session.lastResponse);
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

  /** Resumed by itself once: a recovered chat a server replace cut off mid-turn (the daemon's verdict, auto-resume.ts). */
  let autoResumed = false;
  function autoResumeIfCutOff(continuable: unknown, resumes: boolean) {
    if (autoResumed || !shouldAutoResume(continuable, resumes) || !recoveredNotice?.onRestart) return;
    autoResumed = true;
    const resume = recoveredNotice.onRestart;
    console.info('[copilot] resuming a chat the session server replace cut off, by itself');
    queueMicrotask(resume);
  }

  /**
   * The continuation the daemon sent as this resumed chat's first prompt (a replace cut it off mid-turn): shown as
   * the user's message it stands for, so the answer below it reads as an answer to something.
   */
  function showContinued(sess: AiChatSession, payload: unknown) {
    const text = continuedPrompt(payload);
    if (!text) return;
    flushSync(() => {
      sess.isProcessing = true;
      sess.updateStatus('Thinking...', sess.lastResponse);
      sess.messages = [...sess.messages, { id: crypto.randomUUID(), role: 'user', content: text, timestamp: new Date() }];
    });
  }
  /** Silence budget for a create — see CREATE_SILENCE_MS in AcpChat (a cold remote start is slow). */
  const CREATE_SILENCE_MS = 60_000;

  /**
   * "Run locally instead" was taken after the bridge failed: from then on this chat's create is
   * `ai:localFallback` — the in-GUI client — rather than `copilot:create`. Plain: handlers only.
   */
  let localFallback = false;

  /**
   * Create / attach / bind / close — the machine all three agent chats share
   * (agent-chat-lifecycle.ts); this chat supplies Copilot's messages. Both go out under the
   * session's correlation id, which a retry renews, so an abandoned attempt's late
   * `copilot:created` cannot bind the chat.
   */
  const lifecycle = createAgentChatLifecycle({
    label: 'Copilot',
    what: '/copilot agent chat',
    get sessionManagerId() { return sessionManagerId; },
    createSilenceMs: CREATE_SILENCE_MS,
    attachSilenceMs: ATTACH_SILENCE_MS,
    sendCreate() {
      reattachFailure = null;
      if (localFallback) {
        send('ai:localFallback', {
          provider: 'copilot',
          correlationId: session.correlationId,
          initialPrompt,
          model: selectedModel || model,
          // The local agent belongs to the same session the remote one failed for; the
          // backend resolves its working directory from this and has no other way to know it.
          sessionManagerId,
          ...(permissionMode ? { permissionMode } : {}),
        });
      } else {
        send('copilot:create', {
          initialPrompt,
          model: selectedModel || model,
          correlationId: session.correlationId,
          sessionManagerId,
          resumeSessionId,
          // Absent means ask — the host's default. Never defaulted to the unrestricted mode here.
          ...(permissionMode ? { permissionMode } : {}),
        });
      }
      return session.correlationId;
    },
    sendAttach(sessionId, takeover) {
      reattachFailure = null;
      send('copilot:attach', {
        sessionId, correlationId: session.correlationId, sessionManagerId,
        // Only ever the holder a refusal named, after the user chose to displace it.
        ...(takeover ? { takeover } : {})
      });
      return session.correlationId;
    },
    // The record is forgotten by the close's answer, never alongside it — see agent-close.
    close(sessionId) { void closeAgentSession('copilot:close', sessionId); },
    forgetRecord(sessionId) { send('desktop:forgetAttachment', { id: sessionId }); },
    watchCreate: watchCreateOn({
      created: 'copilot:created', idField: 'sessionId', refusedOn: ['copilot:error', 'copilot:bridgeFailed']
    }),
    /**
     * This chat's create was answered while it was unmounted: record the session on the desktop
     * now, under the chat slot's own owner, so a reload restores it even if this chat is never
     * shown again. The remount binds it (`takeAnswered`). See AcpChat.
     */
    recordUnmountedBinding(sessionId) {
      if (desktopId) {
        recordAgentAttachment(desktopId, sessionId, 'copilot', selectedModel || model || '', ownerProcessId, sessionManagerId);
      }
    }
  }, {
    onSilent(kind, retry) {
      // A timer or a dropped link, outside Svelte's event handling — paint the failure now. Never
      // a forgotten attachment: unconfirmed is not gone.
      session.updateStatus(kind === 'create' ? 'Could not start' : 'Could not reattach', session.lastResponse);
      reattachFailure = {
        message: kind === 'attach'
          ? 'Could not reattach this chat — the host did not answer.'
          : localFallback
            ? 'Copilot did not start locally — no answer came back.'
            : 'Copilot did not start — the host did not answer.',
        onRetry: retry
      };
      flushSync();
    },
    renewCorrelationId() { session.renewCorrelationId(); },
    onHeldDropped(count) { noteHeldDropped(session, count); }
  }, {
    // The chat's session, read at each use: the start in flight is the session's, not this mount's.
    get pendingStart() { return session.pendingStart; },
    set pendingStart(v) { session.pendingStart = v; }
  });

  /**
   * "Run locally instead" after the bridge failed. A create of its own, with the same deadline: a
   * fallback that is neither created nor refused ends in a stated failure with a Retry.
   */
  function sendLocalFallback(sess: AiChatSession) {
    sess.bridgeFailure = null;
    localFallback = true;
    // From here the chat runs on the in-GUI client, so its catalogue is this machine's.
    modelsHost = undefined;
    send('copilot:listModels', {});
    lifecycle.create();
  }

  /**
   * Whose model catalogue this chat shows: its session manager's host, or undefined for the
   * in-GUI client (no session, or after "Run locally instead"). Plain — only handlers read it.
   */
  let modelsHost: string | undefined;

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    if (sess.sessionId) lifecycle.adopt(sess.sessionId);
    // The session whose turn state a close forgets. Plain: a teardown reads pre-batch signals.
    let boundTurnKey: string | null = sess.sessionId ?? null;
    // A restart of a recovered chat (the overlay stamps the chat it replaced on `init`). Only
    // while this chat is still to be created: once bound, the replaced one is already closed.
    const restartOf = sess.init?.restartOf;
    lifecycle.setSuperseded(!sess.sessionId && !attachSessionId && typeof restartOf === 'string' && restartOf
      ? restartOf : null);
    const unsubCreated = lifecycle.on<CopilotCreatedPayload & { correlationId?: string }>('copilot:created', (payload) => {
      // Binds only on the answer to the attempt in flight, once — and closes the recovered chat a
      // restart replaced in the same step this chat's own record is written below. See AcpChat.
      if (!lifecycle.bind(payload.correlationId, payload.sessionId)) return;
      bindCreated(payload.sessionId);
      showContinued(sess, payload);
    });

    /**
     * The answer to this chat's own create or attach, once the lifecycle has bound it. Reached from
     * `copilot:created`, and from a remount whose create was answered while it was unmounted.
     */
    function bindCreated(sessionId: string) {
      reattachFailure = null;
      // Tell the backend which desktop owns this chat, so a reload can reattach rather than
      // stranding a running session nobody can reach — the same linkage AcpChat records.
      // Preserve the actual owner and host for restore and shutdown.
      // daemonInstanceId: the owning daemon, read as the PTY recorder reads it — see AcpChat.
      if (desktopId) {
        recordAgentAttachment(desktopId, sessionId, 'copilot', selectedModel || model || '', ownerProcessId, sessionManagerId);
      }
      // A session this page created has begun no turns (B11). Never on an attach: its baseline is
      // `copilot:attached`, after the replay — see AcpChat.
      if (!attachSessionId) agentTurns.created(sessionId);
      boundTurnKey = sessionId;

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = sessionId;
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
    }

    const unsubDelta = lifecycle.on<CopilotDeltaPayload>('copilot:delta', (payload) => {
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

    // B11: the daemon announces every turn's beginning, and its end on the idle; both carry the
    // whole turn state. Replayed ones (before `copilot:attached`) wait for that baseline.
    const unsubTurnBegan = lifecycle.on<{ sessionId: string; turnState?: unknown }>('copilot:turnBegan', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const state = readTurnState(payload);
      if (state) agentTurns.apply(payload.sessionId, 'began', state);
    });

    const unsubIdle = lifecycle.on<CopilotIdlePayload>('copilot:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      const turn = readTurnState(payload);
      if (turn) agentTurns.apply(payload.sessionId, 'ended', turn);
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

    const unsubExited = lifecycle.on<{ sessionId: string }>('copilot:exited', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // An exit keeps the record: the journal decides whether the conversation is kept
      // (`transcriptKept`, reopened read-only on restore) or gone (restore forgets it). Only the
      // user's Close forgets here.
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
    const unsubAttached = lifecycle.on<{
      sessionId: string; exited?: boolean; recovered?: boolean;
      busy?: boolean; pendingInput?: boolean; agentSessionId?: string | null;
      resume?: unknown;
      pendingPermissions?: CopilotPermissionRequestPayload[];
      turnState?: unknown;
      continuable?: unknown;
    }>('copilot:attached', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      lifecycle.endReplay();
      // The attach's snapshot (B11), after the replay. None (recovered, or an older daemon): unresolved.
      agentTurns.apply(payload.sessionId, 'snapshot', readTurnState(payload) ?? null);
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
          kept.pendingPermissions = waiting;
          kept.answeredPermission = null;
          sess.updateStatus(
            waiting.length > 0 ? 'Permission requested...'
              : awaitingInput ? 'Waiting for input...' : busy ? 'Responding...' : 'Ready', sess.lastResponse);
        });
        return;
      }
      // The linkage is not reconciled here: an exited chat keeps its record (the journal reports
      // whether its transcript was kept, and restore reopens or forgets on that). Closing is what
      // retires the record; forgetting on exit made a finished chat vanish on the next reload.
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        if (payload.recovered) {
          // How it comes back is the daemon's resume record (kind `copilot`: the SDK's own id for
          // the conversation, which the SDK keeps on disk past the daemon). The one resume path turns
          // it into the restart's init; no record (the agent had exited on its own) is Start over.
          const restart = chatRestart('copilot', parseResumeRecord(payload.resume), { model: selectedModel || model });
          recoveredNotice = {
            message: 'Recovered transcript — this session ended when the session daemon restarted. '
              + (restart.resumes
                ? 'Resume asks Copilot to continue this conversation.'
                : 'Close this chat to discard it, or Start over for a new conversation.'),
            ...(onRestart ? {
              onRestart: () => {
                lifecycle.requestRestart();
                onRestart(restart.init);
              },
              restartLabel: restart.label
            } : {})
          };
          autoResumeIfCutOff(payload.continuable, restart.resumes);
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

    const unsubDisplaced = lifecycle.on<{ sessionId: string }>('copilot:displaced', (payload) => {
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

    const unsubError = lifecycle.on<CopilotErrorPayload & { correlationId?: string; requestId?: string; code?: string; holderClientId?: string }>('copilot:error', (payload) => {
      // An error the session reported sets errorReported (B11); a failed send ends its turn.
      if (payload.sessionId && payload.sessionId === sess.sessionId) {
        const turn = readTurnState(payload);
        if (turn) agentTurns.apply(payload.sessionId, 'ended', turn);
      }
      // A permission answer that did not land: the agent is still blocked on that tool call, so
      // its card comes back with the failure — the turn is not over and nothing else changes.
      if (payload.requestId && kept.answeredPermission?.requestId === payload.requestId
          && payload.sessionId === sess.sessionId) {
        const failed = kept.answeredPermission;
        kept.answeredPermission = null;
        flushSync(() => {
          kept.pendingPermissions = [{ ...failed, failure: payload.error },
            ...kept.pendingPermissions.filter((p) => p.requestId !== failed.requestId)];
          sess.isProcessing = true;
          sess.updateStatus('Permission requested...', sess.lastResponse);
        });
        return;
      }
      // The refusal sent for a stopped turn's request found it already released: nothing to say.
      if (payload.requestId && sess.turnAbandoned && payload.sessionId === sess.sessionId) return;
      if (!sess.isOurReply(payload, attachSessionId)) return;
      // A refused reattach, matched by the session it named or by the request it answers (the
      // error may name only the latter) — the same rule as AcpChat's. The lifecycle reads it:
      // proven gone forgets the record; held elsewhere offers the takeover; anything else is
      // "could not verify" — kept, reported, offered a retry.
      const unboundAttach = !!attachSessionId && !sess.sessionId
        && (payload.sessionId === attachSessionId || payload.correlationId === sess.correlationId);
      if (unboundAttach) {
        reattachFailure = lifecycle.refuseAttach(payload as typeof payload & { error: string });
      } else if (!sess.sessionId) {
        // The create itself was refused: nothing was created, so there is nothing to close later.
        lifecycle.startFailed();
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

    const unsubToolStart = lifecycle.on<CopilotToolStartPayload>('copilot:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordToolStart(payload.toolName, payload.toolCallId);
      if (sess.turnAbandoned) { flushSync(); return; }
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool({ name: payload.toolName, args: summarizeToolArgs(payload.args) });
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = lifecycle.on<CopilotToolCompletePayload>('copilot:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordToolEnd();
      if (sess.turnAbandoned) { flushSync(); return; }
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    // The stats strip (agent-stats.svelte.ts): each model call's tokens, premium-request
    // multiplier and quota, and how full the context window is. Mutate, then flush (flush-sync).
    const unsubUsage = lifecycle.on<CopilotUsagePayload>('copilot:usage', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordModel(payload.model);
      sess.stats.recordUsage({
        inputTokens: payload.inputTokens,
        outputTokens: payload.outputTokens,
        cacheReadTokens: payload.cacheReadTokens,
        cacheWriteTokens: payload.cacheWriteTokens
      });
      sess.stats.recordPremiumRequests(payload.cost);
      sess.stats.recordTurnDuration(payload.durationMs);
      for (const q of parseCopilotQuotas(payload.quotaSnapshots)) sess.stats.recordQuota(q);
      flushSync();
    });

    const unsubContextUsage = lifecycle.on<CopilotContextUsagePayload>('copilot:contextUsage', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      sess.stats.recordContext(payload.currentTokens, payload.tokenLimit);
      flushSync();
    });

    const unsubReasoning = lifecycle.on<CopilotReasoningPayload>('copilot:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        reasoningContent += payload.content;
      });
    });

    const unsubCompactionStart = lifecycle.on<CopilotCompactionStartPayload>('copilot:compactionStart', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = true;
        sess.updateStatus('Compacting context...', sess.lastResponse);
      });
    });

    const unsubCompactionComplete = lifecycle.on<CopilotCompactionCompletePayload>('copilot:compactionComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // flushSync: compaction indicator mutated from a WS handler — paint now.
      flushSync(() => {
        isCompacting = false;
        sess.updateStatus(sess.isProcessing ? 'Responding...' : 'Ready', sess.lastResponse);
      });
    });

    const unsubInputRequest = lifecycle.on<CopilotInputRequestPayload>('copilot:inputRequest', (payload) => {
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
    const unsubPermission = lifecycle.on<CopilotPermissionRequestPayload>('copilot:permissionRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
      if (lifecycle.replaying) return;
      if (sess.turnAbandoned) {
        send('copilot:permissionResponse', { sessionId: payload.sessionId, requestId: payload.requestId, decision: 'deny' });
        return;
      }
      if (kept.pendingPermissions.some((p) => p.requestId === payload.requestId)) return;
      // flushSync: permission prompt + status mutated from a WS handler — paint now.
      flushSync(() => {
        kept.pendingPermissions = [...kept.pendingPermissions, toPrompt(payload)];
        sess.isProcessing = true;
        sess.updateStatus('Permission requested...', sess.lastResponse);
      });
    });

    // Decided — here, in another window that held the chat, or released by the host as the
    // session ended. Clearing is always safe; it never decides anything.
    const unsubPermissionResolved = lifecycle.on<CopilotPermissionResolvedPayload>('copilot:permissionResolved', (payload) => {
      if (payload.sessionId !== sess.sessionId || !payload.requestId) return;
      if (kept.answeredPermission?.requestId === payload.requestId) kept.answeredPermission = null;
      if (!kept.pendingPermissions.some((p) => p.requestId === payload.requestId)) return;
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
      // The create is over: nothing was created here. "Run locally instead" starts its own.
      lifecycle.startFailed();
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
      // it, doubling every token. Re-registering the handlers above is all a live session needs —
      // with what it sent while no chat was mounted, which the lifecycle held (below).
    } else if (sess.pendingStart?.kind === 'answered') {
      // This chat's create was answered while it was unmounted: the session is running and
      // already recorded on the desktop (recordUnmountedBinding). Bind it now — never create again.
      const sessionId = lifecycle.takeAnswered();
      if (sessionId) bindCreated(sessionId);
    } else if (lifecycle.resumePending()) {
      // Remounted while this chat's own create or attach is still out: wait for ITS answer
      // rather than start a second session nothing would ever close.
    } else if (attachSessionId) {
      lifecycle.attach(attachSessionId);
    } else {
      lifecycle.create();
    }
    // What arrived for this chat's session while it was unmounted, in order, once — see AcpChat.
    lifecycle.deliverHeld();
    send('copilot:listModels', listModelsRequest);

    // The link dropped: nothing held is the daemon's answer any more.
    const unsubTurnLink = onConnectionChange((change) => {
      if (change.status === 'disconnected' && sess.sessionId) agentTurns.invalidate(sess.sessionId);
    });

    return () => {
      unsubTurnLink();
      unsubCreated();
      unsubDelta();
      unsubTurnBegan();
      unsubIdle();
      unsubExited();
      unsubAttached();
      unsubError();
      unsubDisplaced();
      unsubToolStart();
      unsubToolComplete();
      unsubUsage();
      unsubContextUsage();
      unsubReasoning();
      unsubCompactionStart();
      unsubCompactionComplete();
      unsubInputRequest();
      unsubPermission();
      unsubPermissionResolved();
      unsubModels();
      unsubBridgeFailed();

      // Close the SESSION only when the chat itself was closed — never on an incidental unmount
      // (a re-render, a page teardown), which is what made a running chat disappear on reload.
      // `sess.closing`, not `!sess.active`: teardown sees pre-batch signal values — see
      // AiChatSession.closing. What a close ends is the lifecycle's to decide (see AcpChat).
      if (sess.closing && boundTurnKey) agentTurns.forget(boundTurnKey);
      lifecycle.teardown(sess.closing);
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
            {#if kept.pendingPermissions.length > 1}
              <span class="copilot-permission-more">(+{kept.pendingPermissions.length - 1} more waiting)</span>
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
