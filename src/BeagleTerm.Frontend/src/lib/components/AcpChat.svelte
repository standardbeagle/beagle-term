<script lang="ts">
  import { untrack } from 'svelte';
  import AcpSettingControls from './AcpSettingControls.svelte';
  import AskGuard from './AskGuard.svelte';
  import AcpPermissionControl from './AcpPermissionControl.svelte';
  import AcpActivity from './AcpActivity.svelte';
  import AcpSignInCard from './AcpSignInCard.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import AcpQuestionCard from './AcpQuestionCard.svelte';
  import AiChat from '$lib/components/AiChat.svelte';
  import { putBackUnsent } from '$lib/utils/put-back-unsent';
  import type { AiChatProviderConfig } from '$lib/components/AiChat.svelte';
  import { acpAgent, agentFace } from '$lib/utils/dock-identity';
  import ChatQueue from '$lib/components/ai/ChatQueue.svelte';
  import type { ChatQueueOp } from '$lib/stores/chat-queue';
  import type { AcpTerminalState } from '$lib/stores/acp-terminals.svelte';
  import AcpTerminalBlock from './AcpTerminalBlock.svelte';
  import { acpChatStateOf } from '$lib/stores/acp-chat-state.svelte';
  import { createAcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import { createAcpSessionLink, type AcpChatContext } from '$lib/stores/acp-session-link.svelte';
  import type { AiChatInit, AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { runQueueOp } from '$lib/stores/chat-queue-state.svelte';
  import type { ChatTurnFoldRow } from '$lib/stores/chat-turn-fold';
  import { notDeliveredWord } from '$lib/stores/given-list.svelte';
  import { send } from '$lib/stores/messages';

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

  // The shared shell resolves the agent's relative paths, and opens "Terminal here", against this.
  $effect(() => { if (cwd && !session.agentCwd) session.agentCwd = cwd; });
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

  /** The props, for the chat's parts, which read them at each use. */
  const chat: AcpChatContext = {
    get session() { return session; },
    get command() { return command; },
    get initialPrompt() { return initialPrompt; },
    get cwd() { return cwd; },
    get sessionManagerId() { return sessionManagerId; },
    get desktopId() { return desktopId; },
    get ownerProcessId() { return ownerProcessId; },
    get attachSessionId() { return attachSessionId; },
    get resumeAgentSessionId() { return resumeAgentSessionId; },
    get permission() { return permission; },
    get openedByCaller() { return openedByCaller; },
    get onRestart() { return onRestart; },
    get onContinueInClaude() { return onContinueInClaude; }
  };

  const prompts = createAcpPrompts(chat);
  const link = createAcpSessionLink(chat, prompts);

  // Name the agent in the header. Which CLI is on the other end of the pipe is the one thing
  // a user cannot otherwise tell — every ACP agent renders through this same panel.
  const agent = $derived(acpAgent(command || link.attachedCommand));
  const agentWord = $derived(command || link.attachedCommand ? agentFace(agent).label : '');
  const providerConfig: AiChatProviderConfig = $derived({
    title: agentWord ? `${agentWord} (ACP)` : 'Agent (ACP)',
    agent,
    assistantLabel: agentWord || 'Agent',
    emptyStateText: agentWord
      ? `Ask ${agentWord}.`
      : 'Ask the ACP agent (configure via BEAGLE_ACP_COMMAND).',
  });

  let showReasoning = $state(false);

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

  function setConfigOption(optionId: string, value: string) {
    if (!session.sessionId) return;
    send('acp:setConfigOption', { sessionId: session.sessionId, optionId, value });
  }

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
    kept.answeredPermissions = [];
    kept.reasoningContent = '';
    activity.noteUserResponded();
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
  reattachFailure={link.reattachFailure}
  recoveredNotice={link.recoveredNotice}
  {session}
  promptCacheId={session.sessionId ? `acp-${session.sessionId}` : null}
  {desktopId}
  provider={providerConfig}
  onSetup={link.setup}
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
      onchange={(level) => void prompts.setPermission(level)}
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
        <button type="button" class="acp-option-btn" data-testid="acp-review-always-ask" disabled={prompts.remembering}
          onclick={() => void prompts.remember(kept.lastAllowed!.requestId, 'ask')}>Always ask about this</button>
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
      <AcpSignInCard signIn={kept.signedOut} onRetry={link.retrySignIn} />
    {/if}
    <AskGuard asked={kept.pendingPermission?.requestId ?? null}>
      {#if kept.pendingPermission?.elicitation}
        <div class="acp-permission">
          {#key kept.pendingPermission.requestId}
            <AcpQuestionCard
              elicitation={kept.pendingPermission.elicitation}
              failure={kept.pendingPermission.failure}
              draft={kept.pendingPermission.draft}
              onAnswer={prompts.answerQuestion}
              onCancel={() => prompts.respondPermission(null)}
              onDismiss={prompts.dismissPermission}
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
                <button type="button" class="acp-option-btn" onclick={() => prompts.respondPermission(opt.optionId)}>
                  {opt.name ?? opt.optionId}
                </button>
              {/each}
              {#if kept.pendingPermission.review?.canRemember}
                <button type="button" class="acp-option-btn" data-testid="acp-review-always" disabled={prompts.remembering}
                  title="Allow exactly this, in this project, without asking again"
                  onclick={() => void prompts.remember(kept.pendingPermission!.requestId, 'allow')}>Always allow in this project</button>
              {/if}
              <button type="button" class="acp-option-btn cancel" onclick={() => prompts.respondPermission(null)}>
                Cancel
              </button>
              {#if kept.pendingPermission.failure}
                <button
                  type="button"
                  class="acp-option-btn dismiss"
                  data-testid="acp-permission-dismiss"
                  title="Close this prompt without answering"
                  onclick={prompts.dismissPermission}
                >Dismiss</button>
              {/if}
            </div>
          </div>
        </div>
      {/if}
    </AskGuard>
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
