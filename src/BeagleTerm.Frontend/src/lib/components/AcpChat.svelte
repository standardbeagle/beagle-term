<script lang="ts">
  import { flushSync } from 'svelte';
  import ProviderModelSelect from './ProviderModelSelect.svelte';
  import AcpActivity from './AcpActivity.svelte';
  import { createAcpActivity } from '$lib/stores/acp-activity.svelte';
  import { isTwoStageSetting } from '$lib/utils/provider-model';
  import { send, on } from '$lib/stores/messages';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import {
    provesSessionGone, heldElsewhereHolder, takeoverOffer, DISPLACED_MESSAGE, startPendingAttempt
  } from '$lib/stores/agent-attempt';
  import { summarizeToolArgs } from '$lib/utils/tools';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig, AiChatHelpers } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { recordAgentAttachment } from '$lib/stores/agent-attachment';
  import { closeAgentSession, reportUnconfirmedStartClose } from '$lib/stores/agent-close';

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
    /** Reopens this chat from the overlay stack with what a restart should carry. */
    onRestart?: (init: { command?: string; cwd?: string; resumeAgentSessionId?: string }) => void;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, command, initialPrompt, cwd, sessionManagerId, desktopId, ownerProcessId,
        attachSessionId, resumeAgentSessionId, onRestart, onClose, onBackground, onInsertCommand }: Props = $props();

  const agentLabel = $derived(command?.trim().split(/\s+/)[0] ?? '');

  // Name the agent in the header. Which CLI is on the other end of the pipe is the one thing
  // a user cannot otherwise tell — every ACP agent renders through this same panel.
  const providerConfig: AiChatProviderConfig = $derived({
    title: agentLabel ? `${agentLabel} (ACP)` : 'Agent (ACP)',
    icon: '\u{1F50C}',
    assistantLabel: agentLabel || 'Agent',
    accentColor: 'accent-green',
    emptyStateText: agentLabel
      ? `Ask ${agentLabel}.`
      : 'Ask the ACP agent (configure via BEAGLE_ACP_COMMAND).',
  });

  let reasoningContent = $state('');
  let showReasoning = $state(false);

  /**
   * Settings the agent reports about itself (opencode: model / mode / effort). Discovered at
   * session/new and refreshed whenever the agent applies a change — the agent stays the source
   * of truth, so the UI never assumes a requested value took effect.
   */
  interface AcpConfigChoice { value: string; name?: string }
  interface AcpConfigOption {
    id: string;
    name?: string;
    category?: string;
    type?: string;
    currentValue?: string;
    options?: AcpConfigChoice[];
  }
  let configOptions = $state<AcpConfigOption[]>([]);

  // Live view of the agent's work, built from the raw acp:update stream.
  const activity = createAcpActivity();

  /**
   * Puts a marker in the transcript the first time a batch produces a tool call, so the run
   * renders where it happened — between the text before it and the text after.
   *
   * The position is approximate on purpose. Agents run tools concurrently, a backgrounded
   * command lands whenever it lands, and a file read early in a turn can shape prose written
   * much later; the protocol reports none of that. What it does report is order of arrival, and
   * "the tools that ran between these two passages" is a general timeline rather than a claim
   * about causality.
   */
  // Batches already marked, so a long turn does not scan the whole transcript per update.
  const placedBatches = new Set<string>();

  function placeBatchMarker(sess: AiChatSession) {
    const batchId = activity.currentBatchId;
    if (!batchId) return;
    if (placedBatches.has(batchId)) return;
    if (sess.messages.some((m) => m.toolBatchId === batchId)) { placedBatches.add(batchId); return; }
    placedBatches.add(batchId);

    sess.messages = [...sess.messages, {
      id: crypto.randomUUID(),
      role: 'tools',
      content: '',
      timestamp: new Date(),
      toolBatchId: batchId
    }];
  }

  function setConfigOption(optionId: string, value: string) {
    if (!session.sessionId) return;
    send('acp:setConfigOption', { sessionId: session.sessionId, optionId, value });
  }

  interface AcpPermissionOption { optionId: string; name?: string; kind?: string; }
  interface AcpPermissionPrompt {
    requestId: string;
    title: string;
    options: AcpPermissionOption[];
    /** Set when an answer to this prompt was not delivered: shown on the card, with Dismiss. */
    failure?: string;
  }
  let pendingPermission = $state<AcpPermissionPrompt | null>(null);

  /**
   * The prompt the user last answered, until the turn moves on. The card is dismissed on the
   * click, so when the host reports that answer was not delivered (an `acp:error` carrying its
   * `requestId`) this is what puts the question back — it used to simply vanish, leaving the agent
   * blocked behind a panel that said "Responding...". Plain: only handlers read it.
   */
  let answeredPermission: AcpPermissionPrompt | null = null;

  // The prompt's details are this component's; the FACT that the agent is blocked on the user
  // belongs on the shared session, where the chat's own ring and the overlay's switcher tab
  // both read it (`session.blockedOnUser`). One write, here, so every path that sets or clears
  // the prompt is covered.
  $effect(() => {
    session.providerNeedsInput = pendingPermission !== null;
  });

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
    pendingPermission = null;
    answeredPermission = null;
    reasoningContent = '';
    activity.noteUserResponded();
    // Settled without the agent: what it left running will not report again.
    activity.noteTurnEnded();
  }

  /**
   * Drops a prompt whose answer could not be delivered, locally and without sending anything —
   * the way out when re-answering keeps failing (the request was already released, or the agent
   * is gone). If the agent is in fact still blocked, Stop releases it.
   */
  function dismissPermission() {
    pendingPermission = null;
    answeredPermission = null;
  }

  function respondPermission(optionId: string | null) {
    if (!pendingPermission) return;
    if (!session.sessionId) {
      // Nothing to deliver it to. Say so on the card instead of leaving a dead button.
      pendingPermission = { ...pendingPermission, failure: 'This chat is not connected to its agent.' };
      return;
    }
    const { failure: _previous, ...prompt } = pendingPermission;
    answeredPermission = prompt;
    send('acp:permissionResponse', optionId
      ? { sessionId: session.sessionId, requestId: prompt.requestId, optionId }
      : { sessionId: session.sessionId, requestId: prompt.requestId, cancelled: true });
    pendingPermission = null;
    // The agent is unblocked as of now, so its silence clock starts here — not back when it
    // asked. Without this the wait the user just spent deciding would be reported as the
    // agent's own silence the instant they clicked.
    activity.noteUserResponded();
    // The turn that asked is still running; an idle chat that answered a prompt stayed on
    // "Ready" with the composer open while the agent went back to work.
    session.isProcessing = true;
    session.updateStatus('Responding...', session.lastResponse);
  }

  /**
   * The session id this component bound, kept OUTSIDE the session store. The store's `close()`
   * clears its session id and its `init` in the same call, so by the time the component's
   * cleanup runs the store no longer knows which agent it was — and the guard that sends
   * `acp:close` could never be true. Closing a chat then left its agent running on the host
   * and its layout record in place, and the next reload reopened the chat the user had closed.
   */
  let boundSessionId: string | null = null;

  /**
   * The session an `acp:attach` named, from the send until it binds (`acp:created`) or the host
   * refuses it. A chat the user closes in that window has no bound id yet, and the teardown sent
   * nothing: the agent ran on and its record reopened the closed chat on the next reload. Unlike
   * a create, a reattach already knows the id, so the teardown closes it directly. Cleared on a
   * refusal — "could not verify" keeps the record for a retry, and proof of "gone" has already
   * forgotten it. Plain, not `$state`: read from the teardown.
   */
  let attachingSessionId: string | null = null;

  /**
   * Set when the user took the recovered notice's restart. This chat is then closed to make way
   * for its replacement, not discarded: its teardown must NOT send `acp:close` (which deletes the
   * daemon's stored transcript) or forget the desktop record, because the replacement has not
   * been created yet and may never be — a missing agent binary or a dead bridge used to cost the
   * recovered conversation. The replacement closes it once its own `acp:created` has arrived
   * (`supersededSessionId`). Plain, read from the teardown — see AiChatSession.closing.
   */
  let restartRequested = false;

  /**
   * The recovered chat this one replaced (the overlay's `restartOf`), until it has been closed.
   * Same ordering as ClaudeChat.supersededProcessId. The GUI still routes the old id: its
   * `acp:attach` registered the host, and only an `acp:close` removes it.
   */
  let supersededSessionId: string | null = null;

  function closeSuperseded() {
    if (!supersededSessionId) return;
    void closeAgentSession('acp:close', supersededSessionId);
    supersededSessionId = null;
  }

  /**
   * True from an attach until the host says the replay is over (`acp:attached`). Replayed events
   * are HISTORY: a permission request in there was answered long ago, and an idle in there ended
   * a turn that may since have restarted. What is live is stated once, at the end.
   */
  let replaying = false;
  let lastReplayedPermission: { requestId: string; title: string; options: AcpPermissionOption[] } | null = null;

  /**
   * Silence budget for a create. Generous, because `session/new` is where a real agent loads its
   * config — measured at ~6s for opencode, longer on a cold remote — and a slow start must not be
   * reported as a failed one. A create with no deadline at all left the panel on "Starting…"
   * forever when the host never answered, with Close as the only control.
   */
  const CREATE_SILENCE_MS = 60_000;

  /**
   * The session/update kinds that only occur inside a turn (ACP: agent_message_chunk,
   * agent_thought_chunk, tool_call, tool_call_update, plan). Everything else —
   * available_commands_update, current_mode_update, config_option_update, session_info_update —
   * is the agent describing itself, and says nothing about a turn.
   */
  const TURN_UPDATE_KINDS: ReadonlySet<string> = new Set([
    'agent_message_chunk', 'agent_thought_chunk', 'tool_call', 'tool_call_update', 'plan'
  ]);

  /**
   * The correlation id of an `acp:create` that has not been answered — neither `acp:created`,
   * nor an error, nor an exit during the handshake. A chat closed in that window has no session
   * id to close yet; the teardown uses this to close the session when the answer does arrive.
   * Plain, not `$state`: it is read from the teardown (see `boundSessionId`).
   */
  let pendingCreateId: string | null = null;

  /**
   * Outlives the component, on purpose and narrowly: closes the one session an abandoned
   * `acp:create` turns into. Matched on that create's correlation id and nothing else, and gone
   * as soon as the create is answered either way, or goes silent. Without it the host finishes
   * creating the agent after the panel is gone, and an agent session survives every disconnect
   * by design — nothing would ever close it.
   */
  function closeWhenCreated(correlationId: string) {
    let dispose = () => {};
    const unsubCreated = on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
      if (payload.correlationId !== correlationId) return;
      dispose();
      // Confirmed or reported like any other close (agent-close).
      void closeAgentSession('acp:close', payload.sessionId);
    });
    const failed = (payload: { correlationId?: string }) => {
      if (payload.correlationId === correlationId) dispose();
    };
    const unsubError = on<{ correlationId?: string }>('acp:error', failed);
    const unsubExited = on<{ correlationId?: string }>('acp:exited', failed);
    const clearDeadline = startPendingAttempt({
      correlationId, timeoutMs: CREATE_SILENCE_MS, onSilence: () => {
        dispose();
        // Neither created nor refused: an agent may be running that nothing will close. Say so.
        reportUnconfirmedStartClose('the agent');
      }
    });
    dispose = () => {
      unsubCreated();
      unsubError();
      unsubExited();
      clearDeadline();
    };
  }

  function sendCreate(sess: AiChatSession) {
    reattachFailure = null;
    settleAttach();
    pendingCreateId = sess.correlationId;
    send('acp:create', {
      command, initialPrompt, cwd, correlationId: sess.correlationId, sessionManagerId,
      resumeAgentSessionId
    });
    // Settles on silence AND on the link dropping (agent-attempt.ts): a bare deadline waited out
    // its whole budget against a socket that had already gone, as Copilot's once did.
    clearAttachDeadline = startPendingAttempt({ correlationId: sess.correlationId, timeoutMs: CREATE_SILENCE_MS, onSilence: () => {
      settleAttach();
      flushSync(() => {
        sess.updateStatus('Could not start', sess.lastResponse);
        reattachFailure = {
          message: 'The agent did not start — the host did not answer.',
          // A fresh id, so the abandoned attempt's late answer cannot bind this chat.
          onRetry: () => { sess.renewCorrelationId(); sendCreate(sess); }
        };
      });
    } });
  }

  /**
   * Silence budget for a reattach. Deliberately longer than the 15s liveness check upstream: the
   * host has to open the journal and replay a transcript, and a slow replay must not be reported
   * as a dead one.
   */
  const ATTACH_SILENCE_MS = 20_000;

  /** Set when an attach was neither confirmed nor refused — see AiChat's `reattachFailure`. */
  let reattachFailure = $state<{ message: string; onRetry: () => void; actionLabel?: string } | null>(null);

  /**
   * Set when `acp:attached` says the transcript came from a previous session daemon: the
   * conversation is on screen, the agent behind it is not. Rendered by AiChat as a standing
   * notice; Close is what retires the record (acp:close drops the journal entry and its file).
   */
  let recoveredNotice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>(null);
  let clearAttachDeadline: (() => void) | null = null;

  function settleAttach() {
    clearAttachDeadline?.();
    clearAttachDeadline = null;
  }

  /**
   * Reattach: the agent is already running on its host. It answers with `acp:created` bound to
   * this correlation id, then replays everything it produced while detached, so the ordinary
   * handlers rebuild the conversation with no restore-specific rendering.
   *
   * The deadline is the point. The only settlements are `acp:created` and `acp:error`; if the
   * host answers neither — the journal call wedged, the bridge dropped in the window between the
   * liveness check and this attach — the panel used to sit on "Starting…" forever, and the only
   * control left was Close, which KILLS an agent that is probably still running.
   */
  function sendAttach(sess: AiChatSession, sessionId: string, takeover?: string) {
    reattachFailure = null;
    settleAttach();
    replaying = true;
    lastReplayedPermission = null;
    attachingSessionId = sessionId;
    // The host answers a retry that overlaps its first replay without replaying again, and the
    // created handler below ignores a second created once bound — so retrying is safe even when
    // the first attempt was merely slow rather than lost.
    send('acp:attach', {
      sessionId, correlationId: sess.correlationId, sessionManagerId,
      // Only ever the holder a refusal named, after the user chose to displace it.
      ...(takeover ? { takeover } : {})
    });
    clearAttachDeadline = startPendingAttempt({ correlationId: sess.correlationId, timeoutMs: ATTACH_SILENCE_MS, onSilence: () => {
      // Dispose, not just forget: the deadline's own progress subscription must go too, or every
      // retry leaves one more behind (.claude/rules/cleanup-on-destroy).
      settleAttach();
      // flushSync: fires off a timer outside Svelte's event handling — paint the failure now.
      flushSync(() => {
        sess.updateStatus('Could not reattach', sess.lastResponse);
        reattachFailure = {
          message: 'Could not reattach this chat — the host did not answer.',
          // Deliberately NOT desktop:forgetAttachment: we could not verify, which is not the
          // same as gone, and deleting the record would strand a running agent for good.
          //
          // A fresh correlation id per attempt. The daemon serialises attaches, so the slow first
          // attempt's whole replay still arrives — ahead of this one's — and with the same id it
          // bound the chat and then this attempt's replay landed on top of it, every token twice.
          // Under a new id the stale created is ignored and its replay is dropped as unbound.
          onRetry: () => { sess.renewCorrelationId(); sendAttach(sess, sessionId); }
        };
      });
    } });
  }

  function setup(sess: AiChatSession, helpers: AiChatHelpers): () => void {
    const unsubCreated = on<{ sessionId: string; correlationId?: string }>('acp:created', (payload) => {
      if (payload.correlationId !== sess.correlationId) return;
      // Already bound: this is the answer to a retried attach whose first answer arrived after
      // all. Binding again would re-record the attachment and re-run the initial prompt.
      if (sess.sessionId) return;
      settleAttach();
      pendingCreateId = null;
      attachingSessionId = null;
      reattachFailure = null;
      boundSessionId = payload.sessionId;
      // The agent exists — resumed, or fresh after a refused resume. Only now is the recovered
      // transcript this chat replaced no longer the one copy of the conversation. Its record goes
      // in the same step this chat's own is written below, so a reload never restores both.
      closeSuperseded();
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
        recordAgentAttachment(desktopId, payload.sessionId, 'acp', command ?? '', ownerProcessId, sessionManagerId);
      }

      // flushSync: new-session readiness + initial-prompt message from a WS handler — paint now.
      flushSync(() => {
        sess.sessionId = payload.sessionId;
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
    });

    const unsubDelta = on<{ sessionId: string; content: string }>('acp:delta', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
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

    const unsubReasoning = on<{ sessionId: string; content: string }>('acp:reasoning', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      activity.noteActivity();
      // flushSync: streamed reasoning text mutated from a WS handler — paint live.
      flushSync(() => {
        reasoningContent += payload.content;
      });
    });

    const unsubIdle = on<{ sessionId: string }>('acp:idle', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // A stopped turn the agent has now ended itself: nothing of it is left to ignore.
      sess.endAbandonedTurn();
      // The turn is over: an answer from it can no longer fail in a way worth re-asking.
      answeredPermission = null;
      // flushSync: finalizes streaming state + status from a WS handler — paint now.
      flushSync(() => {
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // Nothing the finished turn asked can be answered now (the same rule as Copilot's idle).
        pendingPermission = null;
        // The turn is over, so any outstanding block is over with it. A stale flag would
        // otherwise suppress the silence warning for the whole of the NEXT turn.
        activity.noteUserResponded();
        // Tool calls the finished turn left open stop their clocks (and the 1s tick) here.
        activity.noteTurnEnded();
        reasoningContent = '';
        sess.updateStatus(sess.isConnected ? 'Ready' : 'Disconnected', sess.lastResponse);
        sess.messages = sess.messages.map(m => m.isStreaming ? { ...m, isStreaming: false } : m);
      });
    });

    const unsubExited = on<{ sessionId: string; correlationId?: string }>('acp:exited', (payload) => {
      // By correlation too: an agent that dies during its handshake exits before this chat has
      // a session id, and matching on the id alone dropped the one event saying so.
      if (!sess.isOurReply(payload, attachSessionId)) return;
      // A replayed exit is history the host restates in acp:attached; act on the live one.
      if (replaying) return;
      settleAttach();
      if (!sess.sessionId) pendingCreateId = null;
      // The agent is gone, so there is nothing left to restore. Drop the desktop linkage now
      // rather than leaving a record a future reload would try (and fail) to reattach.
      send('desktop:forgetAttachment', { id: payload.sessionId });
      // flushSync: exit status mutated from a WS handler — paint now.
      flushSync(() => {
        markExited(sess, helpers, !sess.sessionId);
      });
    });

    function markExited(sess: AiChatSession, helpers: AiChatHelpers, duringStart: boolean) {
      sess.isConnected = false;
      sess.isProcessing = false;
      helpers.setActiveTool(null);
      // Nothing can answer it now; leaving it up invited a click into a dead session.
      pendingPermission = null;
      answeredPermission = null;
      // No agent left to finish what it was running.
      activity.noteTurnEnded();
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
    const unsubAttached = on<{
      sessionId: string; correlationId?: string; exited?: boolean; busy?: boolean;
      pendingPermissionIds?: string[]; recovered?: boolean;
      recoveredFromDaemonInstanceId?: string | null;
      command?: string | null; cwd?: string | null; agentSessionId?: string | null;
    }>('acp:attached', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      replaying = false;
      const live = lastReplayedPermission;
      lastReplayedPermission = null;
      flushSync(() => {
        if (payload.recovered) {
          // The transcript above was read back from a previous daemon's store; the agent died
          // with that daemon. Read-only from here: say so once, where the input would be, and
          // offer the restart — resumed on the agent's side when it kept the session.
          const resume = payload.agentSessionId ?? undefined;
          recoveredNotice = {
            message: 'Recovered transcript — this agent ended when the session daemon restarted. '
              + (resume
                ? 'Resume asks the agent to continue this conversation.'
                : 'Close this chat to discard it, or start a new /acp to continue.'),
            ...(onRestart ? {
              onRestart: () => {
                restartRequested = true;
                onRestart({
                  command: payload.command ?? command,
                  cwd: payload.cwd ?? cwd,
                  resumeAgentSessionId: resume
                });
              },
              restartLabel: resume ? 'Resume' : 'Start new'
            } : {})
          };
          markExited(sess, helpers, false);
          return;
        }
        if (payload.exited) {
          markExited(sess, helpers, false);
          return;
        }
        sess.isProcessing = !!payload.busy;
        sess.messages = sess.messages.map(m => m.isStreaming && !payload.busy ? { ...m, isStreaming: false } : m);
        // No turn running NOW: a replayed call left open is history that will never close.
        if (!payload.busy) activity.noteTurnEnded();
        if (live && payload.pendingPermissionIds?.includes(live.requestId)) {
          pendingPermission = live;
          sess.updateStatus('Permission requested...', sess.lastResponse);
          activity.noteAwaitingUser();
        } else {
          pendingPermission = null;
          activity.noteUserResponded();
          sess.updateStatus(payload.busy ? 'Responding...' : 'Ready', sess.lastResponse);
        }
      });
    });

    const unsubConfigOptions = on<{ sessionId: string; options: AcpConfigOption[] }>(
      'acp:configOptions',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
        // flushSync: the picker is built from $state mutated in a WS handler — paint now.
        flushSync(() => {
          configOptions = payload.options ?? [];
        });
      }
    );

    // Every session/update, raw. This is where a running tool call's status and streamed content
    // arrive — the information a spinner alone cannot convey.
    const unsubUpdate = on<{ sessionId: string; kind: string; update: Record<string, unknown> }>(
      'acp:update',
      (payload) => {
        if (payload.sessionId !== sess.sessionId) return;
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
          placeBatchMarker(sess);
        });
      }
    );

    const unsubDisplaced = on<{ sessionId: string }>('acp:displaced', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      // The agent is alive and now answers to another window; nothing here is forgotten or
      // closed. flushSync: state mutated from a WS handler — paint now.
      flushSync(() => {
        sess.isConnected = false;
        sess.isProcessing = false;
        helpers.setActiveTool(null);
        // The question now belongs to the window that took the agent: an answer from here is
        // refused, and the refusal's handler left this chat stuck on "processing".
        pendingPermission = null;
        answeredPermission = null;
        sess.updateStatus('Open in another window', sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: DISPLACED_MESSAGE,
          timestamp: new Date()
        }];
      });
    });

    const unsubError = on<{ sessionId?: string | null; error: string; correlationId?: string; requestId?: string }>('acp:error', (payload) => {
      if (!sess.isOurReply(payload, attachSessionId)) return;
      const unbound = !sess.sessionId;
      let heldOffer: typeof reattachFailure = null;
      settleAttach();
      // The create itself was refused: nothing was created, so there is nothing to close later.
      if (unbound) pendingCreateId = null;

      // A reattach that failed names a session the host no longer has — it died between the
      // liveness check and this call. Drop the desktop linkage so the next reload does not try
      // it again; without this a dead record reopens a broken chat on every restart. Matched by
      // correlation as well as by id: the error may name only the request it answers.
      if (attachSessionId && unbound
          && (payload.sessionId === attachSessionId || payload.correlationId === sess.correlationId)) {
        // Refused: the GUI dropped its route to the session, so a close could not reach it.
        attachingSessionId = null;
        // Only the host's typed proof ("session-gone") forgets the linkage; any other failure is
        // "could not verify" and keeps it, so a transient blip cannot erase a recoverable chat.
        if (provesSessionGone(payload as { code?: unknown })) {
          send('desktop:forgetAttachment', { id: attachSessionId });
        }
        // Held by another window: alive, so the linkage stays, and the takeover is the user's
        // to choose. A fresh correlation id for it — see the silence retry in sendAttach.
        const holder = heldElsewhereHolder(payload as { code?: unknown; holderClientId?: unknown });
        if (holder) {
          const heldSessionId = attachSessionId;
          heldOffer = takeoverOffer(() => { sess.renewCorrelationId(); sendAttach(sess, heldSessionId, holder); });
        } else if (!provesSessionGone(payload as { code?: unknown })) {
          // Neither gone nor held: "could not verify" — a bridge not yet registered, a transport
          // blip. The record was kept above, so the panel must offer the way back to it; with
          // neither a Retry nor an interruption it was a dead "Error" until the next reload.
          // Same shape as CopilotChat's.
          const sessionId = attachSessionId;
          const retry = () => { sess.renewCorrelationId(); sendAttach(sess, sessionId); };
          heldOffer = { message: payload.error, onRetry: retry };
          if (sessionManagerId) {
            interruptions.report({
              sessionManagerId,
              sessionIds: [sessionId],
              reason: 'unverified',
              what: '/acp agent chat',
              detail: payload.error,
              retry
            });
          }
        }
        replaying = false;
      }

      // The answer to the prompt the user just dismissed did not land. Put the question back —
      // re-answerable, or dismissable if the request is gone for good — instead of letting it
      // vanish while the agent may still be blocked on it.
      const failedAnswer = payload.requestId && answeredPermission?.requestId === payload.requestId
        ? answeredPermission : null;
      if (failedAnswer) answeredPermission = null;

      // flushSync: appends an error message from a WS handler — paint now.
      flushSync(() => {
        if (failedAnswer) {
          pendingPermission = { ...failedAnswer, failure: payload.error };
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
          failedAnswer ? 'Permission requested...' : heldOffer?.actionLabel ? 'Open in another window' : 'Error',
          sess.lastResponse);
        sess.messages = [...sess.messages, {
          id: crypto.randomUUID(),
          role: 'system' as const,
          content: payload.error,
          timestamp: new Date()
        }];
      });
    });

    const unsubToolStart = on<{ sessionId: string; toolName: string; args: string }>('acp:toolStart', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: tool-activity status mutated from a WS handler — paint now.
      flushSync(() => {
        helpers.setActiveTool({ name: payload.toolName, args: summarizeToolArgs(payload.args) });
        sess.updateStatus(`Running ${payload.toolName}...`, sess.lastResponse);
      });
    });

    const unsubToolComplete = on<{ sessionId: string }>('acp:toolComplete', (payload) => {
      if (payload.sessionId !== sess.sessionId || sess.turnAbandoned) return;
      // flushSync: status mutated from a WS handler — paint now.
      flushSync(() => {
        sess.updateStatus('Responding...', sess.lastResponse);
      });
    });

    const unsubPermission = on<{ sessionId: string; request: string }>('acp:permissionRequest', (payload) => {
      if (payload.sessionId !== sess.sessionId) return;
      let req: {
        requestId?: string;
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
      const prompt = {
        requestId: req.requestId,
        title: req.toolCall?.title ?? 'The agent requests permission',
        options: req.options ?? [],
      };
      // History: answered long ago, or released. The host says at the end of the replay whether
      // the last one is still open — see acp:attached.
      if (replaying) {
        lastReplayedPermission = prompt;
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
          pendingPermission = prompt;
          sess.updateStatus('Permission requested...', sess.lastResponse);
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
    // while this chat is still to be created: once bound, the replaced one is already closed.
    const restartOf = sess.init?.restartOf;
    supersededSessionId = !sess.sessionId && !attachSessionId && typeof restartOf === 'string' && restartOf
      ? restartOf : null;

    if (sess.sessionId) {
      boundSessionId = sess.sessionId;
      // Already bound. setup() re-runs whenever this component remounts (a reactive prop shifts,
      // a reconnect re-renders the overlay), and the handlers above have just been re-registered,
      // which is all a live session needs.
      //
      // Emphatically NOT a second acp:attach: attach replays the agent's ENTIRE transcript, and
      // replaying it into a chat that already holds those messages merges the replay with the
      // live stream — every token arrives twice ("**KeyKey features features**"). `acp:create`
      // was guarded against re-running from the start; `acp:attach` was not, and it is the more
      // damaging of the two because the daemon answers it with a whole conversation.
    } else if (attachSessionId) {
      sendAttach(sess, attachSessionId);
    } else {
      sendCreate(sess);
    }

    return () => {
      settleAttach();
      unsubAttached();
      unsubCreated();
      unsubConfigOptions();
      unsubDelta();
      unsubReasoning();
      unsubIdle();
      unsubExited();
      unsubError();
      unsubDisplaced();
      unsubUpdate();
      unsubToolStart();
      unsubToolComplete();
      unsubPermission();

      // Close the AGENT only when the chat itself was closed — `close()` clears `init`, so an
      // inactive session here means the user (or a removed desktop) ended it. An unmount with the
      // session still active is incidental (a re-render, a page teardown), and killing the agent
      // there is what made a running agent disappear on reload. Detached is the resting state;
      // the host detaches on its own when the connection drops.
      //
      // `sess.closing`, not `!sess.active`: this teardown runs with every signal reverted to
      // its pre-batch value, so `active` reads true and `sessionId` reads set even though
      // close() has just cleared both. The old guard was unreachable — see AiChatSession.closing.
      const closing = boundSessionId ?? sess.sessionId;
      if (closing && sess.closing) {
        if (restartRequested) {
          // Closed to be restarted, not discarded. The daemon's stored transcript and the desktop
          // record both stay: the replacement closes them once its own agent exists
          // (`closeSuperseded`), and until then they are the only copy of the conversation — a
          // reload finds it again.
        } else {
          // The record is forgotten by the close's answer, never alongside it — see agent-close.
          void closeAgentSession('acp:close', closing);
        }
      } else if (attachingSessionId && sess.closing) {
        // Closed while its reattach was still in flight: never bound, but the id is known — a
        // direct close, no listener needed. Without it the agent ran on and the record reopened
        // the chat the user had just closed.
        void closeAgentSession('acp:close', attachingSessionId);
      } else if (pendingCreateId && sess.closing) {
        // Closed before `acp:created` came back: no session id to close yet, and the handler
        // that would have learned it has just been unsubscribed. Only on a CLOSE — an unmount
        // that leaves the session open (a desktop switch, a re-render) is followed by a remount
        // that binds this same create's answer, and closing here would kill the agent it adopts.
        closeWhenCreated(pendingCreateId);
      }

      // The user closed this chat (not: it was unmounted) before its agent ever came up. The
      // recovered chat it replaced goes with it — closing is the act that discards a transcript.
      if (sess.closing) closeSuperseded();
    };
  }

  function handleSendMessage(sess: AiChatSession, content: string) {
    send('acp:input', { sessionId: sess.sessionId, content });
  }
</script>

<AiChat
  slashCommands={activity.commands}
  {reattachFailure}
  {recoveredNotice}
  {session}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={handleSendMessage}
  onAbortRequest={abortResponse}
  {onStopSettled}
  {onClose}
  {onBackground}
  {onInsertCommand}
>
  {#snippet headerRightExtra()}
    <!--
      Agent settings come from the agent itself, in the session/new result — there is no
      config file the app reads. Rendering them generically means whatever an agent exposes
      (opencode: model / mode / effort) appears without this component knowing the names.
    -->
    {#each configOptions as opt (opt.id)}
      {#if opt.options?.length}
        {#if isTwoStageSetting(opt.options)}
          <!--
            provider/model values, or simply too many to scan. A <select> forces the user to read
            a flat list whose left half repeats and whose right half is the part they came for.
          -->
          <!-- History is namespaced by AGENT and setting: opencode's models are not gemini's,
               and its model list is not its mode list. `agentLabel` is the CLI the pipe is
               attached to, which is what makes two agents' catalogues distinct. -->
          <ProviderModelSelect
            label={opt.name ?? opt.id}
            choices={opt.options}
            value={opt.currentValue ?? ''}
            disabled={!session.isConnected}
            historyKey={`acp:${agentLabel || 'default'}/${opt.id}`}
            onselect={(value) => setConfigOption(opt.id, value)}
          />
        {:else}
          <label class="acp-config" title={opt.name ?? opt.id}>
            <span class="acp-config-label">{opt.name ?? opt.id}</span>
            <select
              value={opt.currentValue ?? ''}
              disabled={!session.isConnected}
              onchange={(e) => setConfigOption(opt.id, (e.currentTarget as HTMLSelectElement).value)}
            >
              {#each opt.options as choice (choice.value)}
                <option value={choice.value}>{choice.name ?? choice.value}</option>
              {/each}
            </select>
          </label>
        {/if}
      {/if}
    {/each}

    <!-- Stop is the shell's (AiChat), with its confirmation deadline — see onAbortRequest. -->
  {/snippet}

  {#snippet toolBatch(batchId: string)}
    <AcpActivity {activity} {batchId} processing={session.isProcessing} />
  {/snippet}

  {#snippet belowMessages()}
    <!-- Session-level only: the plan and the silence warning. The tool calls themselves are
         inline in the transcript above, beside the text they produced. -->
    <AcpActivity {activity} processing={session.isProcessing} />

    {#if reasoningContent}
      <button type="button" class="reasoning-toggle" onclick={() => showReasoning = !showReasoning}>
        {showReasoning ? 'Hide' : 'Show'} reasoning
      </button>
    {/if}
  {/snippet}

  {#snippet messagesExtra()}
    {#if reasoningContent && showReasoning}
      <div class="reasoning-block"><div class="reasoning-content">{reasoningContent}</div></div>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if pendingPermission}
      <div class="acp-permission">
        <div class="acp-permission-card">
          <div class="acp-permission-title">{pendingPermission.title}</div>
          {#if pendingPermission.failure}
            <!-- The last answer did not land. Answer again, or Dismiss to drop the card locally. -->
            <div class="acp-permission-failure" role="alert" data-testid="acp-permission-failure">
              Your answer was not delivered: {pendingPermission.failure}
            </div>
          {/if}
          <div class="acp-permission-options">
            {#each pendingPermission.options as opt (opt.optionId)}
              <button type="button" class="acp-option-btn" onclick={() => respondPermission(opt.optionId)}>
                {opt.name ?? opt.optionId}
              </button>
            {/each}
            <button type="button" class="acp-option-btn cancel" onclick={() => respondPermission(null)}>
              Cancel
            </button>
            {#if pendingPermission.failure}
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

  .acp-permission {
    display: flex;
    justify-content: center;
    padding: var(--spacing-sm);
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--bg-secondary));
    border-top: 1px solid var(--intent-warning);
  }
  .acp-permission-card { display: flex; flex-direction: column; gap: var(--spacing-sm); width: 100%; }
  .acp-permission-title { font-size: 0.85em; color: var(--fg-secondary); }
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
  .acp-permission-failure { font-size: 0.8em; color: var(--intent-error); }
  .acp-option-btn:hover { filter: brightness(1.1); }

  .acp-config {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-secondary);
  }

  .acp-config-label {
    opacity: 0.7;
  }

  .acp-config select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }

  .acp-config select:disabled {
    opacity: 0.5;
  }
</style>
