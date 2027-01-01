<script lang="ts">
  import { chatPlaces } from '$lib/stores/chat-places.svelte';
  import { untrack } from 'svelte';
  import AcpAsks, { asksInWords } from './AcpAsks.svelte';
  import AcpSettingControls from './AcpSettingControls.svelte';
  import AcpPermissionControl from './AcpPermissionControl.svelte';
  import AcpActivity from './AcpActivity.svelte';
  import AcpSignInCard from './AcpSignInCard.svelte';
  import CallResult from '$lib/components/ai/CallResult.svelte';
  import AcpResumeList from '$lib/components/ai/AcpResumeList.svelte';
  import AiChat from '$lib/components/AiChat.svelte';
  import { putBackUnsent } from '$lib/utils/put-back-unsent';
  import type { AiChatProviderConfig } from '$lib/components/AiChat.svelte';
  import { acpAgent, agentFace } from '$lib/utils/dock-identity';
  import { acpCallerId } from '$lib/utils/chat-caller';
  import ChatQueue from '$lib/components/ai/ChatQueue.svelte';
  import type { ChatQueueOp } from '$lib/stores/chat-queue';
  import type { AcpTerminalState } from '$lib/stores/acp-terminals.svelte';
  import AcpTerminalBlock from './AcpTerminalBlock.svelte';
  import { acpChatStateOf } from '$lib/stores/acp-chat-state.svelte';
  import { showOlderAcp } from '$lib/stores/acp-stream';
  import { addOlderPage, readWholeRecord, type ChatOnHost } from '$lib/stores/chat-history';
  import { changesInAcpRecord, changesOfResults, withMissing, type ChatChanges } from '$lib/utils/chat-changes';
  import { createAcpPrompts } from '$lib/stores/acp-prompts.svelte';
  import { createAcpSessionLink, type AcpChatContext } from '$lib/stores/acp-session-link.svelte';
  import { systemNote, type AiChatInit, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { runQueueOp } from '$lib/stores/chat-queue-state.svelte';
  import type { ChatTurnFoldRow } from '$lib/stores/chat-turn-fold';
  import { send } from '$lib/stores/messages';
  import { tryRequest } from '$lib/stores/rpc';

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
    /** The agent's folder, as far as the window knows it: whose files `@` offers. */
    folder?: string | null;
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
    /** Opens another `/acp` chat with this init, beside this one. */
    onOpenBeside?: (init: AiChatInit) => void;
    /** Goes to another `/acp` chat, by its session id. Null, or why it could not. */
    onShowChat?: (sessionId: string) => string | null;
    /** Opens the list of earlier conversations once the agent is there (`/acp --resume`). */
    resume?: boolean;
    onClose?: () => void;
    /** Ends the agent (Ctrl+C twice); the ✕ (onClose) only closes the view. */
    onEnd?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, command, initialPrompt, cwd, folder = null, sessionManagerId, desktopId, ownerProcessId,
        attachSessionId, resumeAgentSessionId, permission, openedByCaller,
        onRestart, onContinueInClaude, onOpenBeside, onShowChat, resume = false, onClose, onEnd, onBackground, onInsertCommand }: Props = $props();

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
    get onContinueInClaude() { return onContinueInClaude; },
    get onOpenBeside() { return onOpenBeside; }
  };

  const prompts = createAcpPrompts(chat);
  const link = createAcpSessionLink(chat, prompts);

  // Name the agent in the header. Which CLI is on the other end of the pipe is the one thing
  // a user cannot otherwise tell — every ACP agent renders through this same panel.
  const agent = $derived(acpAgent(command || link.attachedCommand));
  const agentWord = $derived(command || link.attachedCommand ? agentFace(agent).label : '');
  /** What its agent posts, asks and waits as. */
  const callerId = $derived(session.sessionId ? acpCallerId(session.sessionId) : null);

  const providerConfig: AiChatProviderConfig = $derived({
    title: agentWord ? `${agentWord} (ACP)` : 'Agent (ACP)',
    agent,
    assistantLabel: agentWord || 'Agent',
    emptyStateText: agentWord
      ? `Ask ${agentWord}.`
      : 'Ask the ACP agent (configure via BEAGLE_ACP_COMMAND).',
  });

  // --- /resume: another conversation of this agent.
  /** The open list of earlier conversations, and the words it is searched for. */
  let resuming = $state.raw<{ query: string } | null>(null);
  const canResume = $derived(!!onOpenBeside && !!onShowChat);

  $effect(() => {
    if (!resume || kept.resumeAsked || !canResume || !session.isConnected || kept.signedOut) return;
    kept.resumeAsked = true;
    resuming = { query: '' };
  });

  /**
   * Commands the chat answers itself. An agent that offers one of that name keeps it. The others are the agents' own, which they do
   * not take over ACP: sent on, the model would read the word as a question.
   */
  const RESUME_COMMAND = { name: 'resume', description: 'Open an earlier conversation: /resume [words to search for]' };
  const offers = (name: string) => activity.commands.some((c) => c.name === name);

  function handleLocalCommand(content: string): boolean {
    const typed = /^\/(resume|login|artifact)(?:\s+([\s\S]*))?$/i.exec(content.trim());
    const name = typed?.[1].toLowerCase();
    if (!name || offers(name)) return false;
    if (name === 'resume' && canResume && session.sessionId && session.isConnected) {
      resuming = { query: (typed![2] ?? '').trim() };
      return true;
    }
    const who = agentWord || 'This agent';
    const login = kept.signedOut?.loginCommand;
    systemNote(session, name === 'login'
      ? `${who} cannot sign in from this chat. ${login ? `Run \`${login}\`` : 'Sign in with its own program'} in a terminal on its host, then ${kept.signedOut ? 'Retry here' : 'start the chat again'}.`
      : name === 'resume' && kept.signedOut ? 'Sign in first: then /resume opens the earlier conversations.'
      : name === 'resume' && !session.isConnected && !session.agentExit ? 'The agent is still starting. /resume works as soon as it is ready.'
      : name === 'resume' && canResume ? 'This agent has ended. /resume works in a chat with a running agent.'
      : `${who} does not offer /${name} in this chat, so it was not sent.`);
    return true;
  }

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

  /** True once the agent took it. A refusal is said in the chat (`acp:error`), with what it says of it. */
  async function setConfigOption(optionId: string, value: string): Promise<boolean> {
    if (!session.sessionId) return false;
    return (await tryRequest('acp:setConfigOption', { sessionId: session.sessionId, optionId, value }, { errorTypes: ['acp:error'] })).ok;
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
    kept.plan.answered(content);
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

  /** A message a card sends for the user. While a turn runs it waits in the queue, like one that is typed then. */
  function tell(message: string) {
    if (!session.isProcessing) {
      session.beginTurn();
      session.messages = [...session.messages, { ...session.point.mark(), role: 'user', content: message }];
      session.isProcessing = true;
      session.updateStatus('Thinking...', session.lastResponse);
      handleSendMessage(session, message);
    } else if (kept.queueSupported) void handleQueueMessage(session, message, false);
    else putBackUnsent(session, message);
  }

  const agentFolder = () => chatPlaces.get(session.sessionId)?.cwd ?? session.agentCwd ?? folder;
  const onHost = (): ChatOnHost => ({ chat: 'acp', id: session.sessionId ?? '', sessionManagerId });

  async function readChanges(signal: AbortSignal): Promise<ChatChanges> {
    const { pages, missing } = await readWholeRecord(onHost(), signal);
    return withMissing(pages.length > 0 ? await changesInAcpRecord(pages, agentFolder(), () => Object.values(session.turnFolds))
      : changesOfResults(kept.results.entries(), Object.values(session.turnFolds), agentFolder()), missing);
  }

  function showOlder(lines: string[]): AiChatSession {
    const page = showOlderAcp(lines);
    kept.results.addOlder(acpChatStateOf(page).results);
    return page;
  }
</script>

{#snippet foldRowView(row: ChatTurnFoldRow)}
  {@const result = kept.results.get(row.id)}
  {#if result}<CallResult {result} />{/if}
  {#each terminalsOf(row) as terminal (terminal.terminalId)}
    <AcpTerminalBlock {terminal} chatSessionId={session.sessionId} {sessionManagerId} />
  {/each}
{/snippet}

<AiChat
  foldRowDetail={{
    has: (row) => terminalsOf(row).length > 0 || kept.results.get(row.id) !== undefined,
    live: (row) => terminalsOf(row).some((t) => t.state === 'running'),
    // The card that asks about it shows it too.
    stands: (row) => row.kind === 'plan' && !(prompts.planWaits && kept.plan.open?.callId === row.id),
    view: foldRowView
  }}
  slashCommands={canResume && !offers('resume') ? [...activity.commands, RESUME_COMMAND] : activity.commands}
  onLocalCommand={handleLocalCommand}
  reattachFailure={link.reattachFailure}
  recoveredNotice={link.recoveredNotice}
  {session}
  surfaceOwner={callerId}
  {desktopId}
  provider={providerConfig}
  onSetup={link.setup}
  asks={asksInWords(kept.pendingPermission) ?? (prompts.planWaits ? 'asks for your approval of its plan' : null)}
  folder={agentFolder()}
  onLoadOlder={() => addOlderPage(session, onHost(), showOlder)}
  onReadChanges={readChanges}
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

  {#snippet emptyExtra()}
    {#if canResume && session.isConnected && !kept.signedOut}
      <button type="button" class="acp-resume-entry" data-testid="acp-resume-entry" onclick={() => { resuming = { query: '' }; }}>Resume an earlier conversation</button>
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if resuming && session.sessionId && onShowChat}
      <AcpResumeList sessionId={session.sessionId} agentName={agentWord || 'This agent'} query={resuming.query}
        onClose={() => { resuming = null; }} onOpen={(c) => link.openConversation(c.id, c.cwd)} onShow={onShowChat} />
    {/if}
    {#if kept.signedOut}
      <AcpSignInCard signIn={kept.signedOut} onRetry={link.retrySignIn} />
    {/if}
    <AcpAsks {kept} {prompts} agentId={callerId} agentName={agentWord || 'The agent'} folds={session.turnFolds}
      onTell={tell} onSetOption={setConfigOption} />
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
    color: var(--tx-category);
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

  .acp-resume-entry { background: var(--bg-tertiary); color: var(--text-primary); border: 1px solid var(--border-color); border-radius: 3px;
    padding: 0.1rem 0.4rem; font-size: 0.75rem; cursor: pointer; }
  .acp-mode-warning { font-size: 0.75rem; color: var(--tx-warn); white-space: nowrap; }
  .acp-last-allowed { display: flex; align-items: center; gap: var(--spacing-sm); font-size: 0.8em; color: var(--fg-secondary); padding: 0 var(--spacing-sm); }
  .acp-last-allowed span { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }

</style>
