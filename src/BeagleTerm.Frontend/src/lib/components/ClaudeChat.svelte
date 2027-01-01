<script lang="ts">
  import { addOlderPage, readWholeRecord, type ChatOnHost } from '$lib/stores/chat-history';
  import { untrack } from 'svelte';
  import AiChat from '$lib/components/AiChat.svelte';
  import { putBackUnsent } from '$lib/utils/put-back-unsent';
  import AskGuard from '$lib/components/AskGuard.svelte';
  import PermissionDialog from '$lib/components/PermissionDialog.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';
  import QuestionDialog from '$lib/components/QuestionDialog.svelte';
  import ChatQueue from '$lib/components/ai/ChatQueue.svelte';
  import ChatRefusalNote from '$lib/components/ai/ChatRefusalNote.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import ThreadHint from '$lib/components/ai/ThreadHint.svelte';
  import ThreadModePicker from '$lib/components/ai/ThreadModePicker.svelte';
  import ChatThreadDiff from '$lib/components/ai/ChatThreadDiff.svelte';
  import { chipLabel, waitingCount, type ChatQueueOp, type ChatQueueTarget, type ChatThreadRow } from '$lib/stores/chat-queue';
  import type { ResumeWanted } from '$lib/utils/claude-command';
  import ClaudeResumeList from '$lib/components/ai/ClaudeResumeList.svelte';
  import { parseResumeCommand, type AskingChat, type ConversationState } from '$lib/stores/claude-conversations';
  import ClaudeExtraFolders from './ai/ClaudeExtraFolders.svelte';
  import ClaudeSettingControls from './ClaudeSettingControls.svelte';
  import type { AiChatProviderConfig } from '$lib/components/AiChat.svelte';
  import { systemNote, type AiChatInit, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { askForThread, cancelSignIn, chatQueueStateOf, runQueueOp, signInToClaude, takeReadyThreads } from '$lib/stores/chat-queue-state.svelte';
  import { chatPlaces } from '$lib/stores/chat-places.svelte';
  import { subagentOf } from '$lib/stores/chat-turns';
  import { createClaudeControls } from '$lib/stores/claude-controls.svelte';
  import { claudePhaseText, showIdle, showPhase, type ClaudePhase } from '$lib/stores/claude-phase';
  import {
    createClaudeProcessLink, type ClaudeChatContext, type ClaudeChatParts, type ClaudeProcessLink
  } from '$lib/stores/claude-process-link.svelte';
  import { createClaudePrompts } from '$lib/stores/claude-prompts.svelte';
  import { createClaudeRecovery } from '$lib/stores/claude-recovery.svelte';
  import { createClaudeStream } from '$lib/stores/claude-stream';
  import { buildClaudeSpawnArgs } from '$lib/utils/claude-pty';
  import { planBefore } from '$lib/utils/tool-call';
  import { changesInClaudeRecord, changesOfCalls, withMissing, type ChatChanges } from '$lib/utils/chat-changes';

  interface Props {
    session: AiChatSession;
    args?: string[];
    initialPrompt?: string;
    cwd?: string;
    terminalSessionId?: string | null;
    sessionManagerId?: string;
    /**
     * Desktop this chat belongs to. Forwarded to AiChat, which owns the panel state ring and
     * escalates to the desktop tab when the agent stops and needs the user. Also recorded with
     * the process so a reload knows which desktop to bring the chat back on.
     */
    desktopId?: string;
    /**
     * The desktop process this chat was opened from or restored against — the chat slot's owner.
     * Recorded with the process as the chat's owner, so a reload reattaches it to the same pane's
     * host. Undefined means the owner is unknown; the record is ownerless and restore adopts it
     * under the desktop's foreground process rather than guessing from the session manager.
     */
    ownerProcessId?: string;
    /**
     * A surviving pipes process to REATTACH to instead of spawning a new CLI. Set by the restore
     * path. Unlike ACP there is no agent journal behind this: the daemon replays the
     * process's output ring, which for a pipes process is the JSONL stream itself, and the
     * ordinary parser rebuilds the conversation from it.
     */
    attachProcessId?: string;
    /**
     * With attachProcessId: the process died with a previous session daemon, and only its
     * persisted stream remains. Nothing is adopted or attached; the stream is read back through
     * `process:transcript` and fed to the same parser a live ring replay goes through, and the
     * chat is read-only over it. Close forgets the stream and the record together.
     */
    recovered?: boolean;
    /**
     * The resume record's argv (resume-records.ts): spawned as given — the record already carries the
     * stream-json protocol flags, the user's own flags and `--resume <id>`. The daemon synthesised it
     * from the previous CLI's init message, so the new process picks the conversation up.
     */
    resumeArgv?: string[];
    /**
     * Starts this chat again in a fresh overlay, supplied by the overlay stack (only it can close
     * and reopen). Receives the init the one resume path (`chatRestart`) built from the record, or the
     * fresh start when there is none. `quiet`: the same chat, read again from its host (under
     * `sessionManagerId`, when that changed) with nobody having asked for a restart.
     */
    onRestart?: (init: AiChatInit, how?: { quiet?: boolean; sessionManagerId?: string; from?: Element | null }) => void;
    onClose?: () => void;
    /** Ends the agent (Ctrl+C twice); the ✕ (onClose) only closes the view. */
    onEnd?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
    /**
     * Shows the terminal a handover started (D8: `claude --resume` the daemon spawned) beside this chat, on the same
     * desktop and under the same owner, attached by its process id. Supplied by the overlay stack.
     */
    onOpenTerminal?: (terminalProcessId: string, info: { sessionManagerId?: string; cwd?: string }) => void;
    /** Opens the chat of a thread the daemon has made room for. Supplied by the overlay stack; without it there are none. */
    onOpenThread?: (thread: { threadOf: string; threadItem: string; title: string }, args: string[]) => void;
    /** Brings a thread's chat, by its process id, to the front. */
    onShowThread?: (chatProcessId: string) => void;
    /** The folder this chat works in, as far as the window knows it: whose project `/resume` lists. */
    folder?: string | null;
    /** Opens a conversation the host started in a chat process. Supplied by the overlay stack; without it there is no `/resume`. */
    onResumed?: (chat: { chatProcessId: string; sessionManagerId?: string; cwd?: string }) => void;
    /** Goes to the chat or terminal that has a conversation: null, or why it could not. */
    onShowConversation?: (holder: { processId: string; sessionManagerId?: string; state: ConversationState; title: string }) => Promise<string | null>;
  }

  let { session, args = [], initialPrompt, cwd, sessionManagerId, desktopId, ownerProcessId, attachProcessId,
        recovered = false, resumeArgv, onRestart, onClose, onEnd, onBackground, onInsertCommand, onOpenTerminal, onOpenThread, onShowThread, folder = null, onResumed, onShowConversation }: Props = $props();

  // The shared shell resolves the agent's relative paths, and opens "Terminal here", against this.
  $effect(() => { if (cwd && !session.agentCwd) session.agentCwd = cwd; });

  /**
   * The daemon's prompt queue for this chat (design §6.1): what is typed while Claude is mid-turn waits in the
   * daemon, which writes it to the CLI at the turn's end. Kept on the session — a desktop switch remounts this
   * component — and shared in shape with ACP's (chat-queue-state.svelte.ts).
   */
  const queueState = chatQueueStateOf(untrack(() => session));

  /** The props, for the chat's parts, which read them at each use. */
  const chat: ClaudeChatContext = {
    get session() { return session; },
    get args() { return args; },
    get initialPrompt() { return initialPrompt; },
    get cwd() { return cwd; },
    get sessionManagerId() { return sessionManagerId; },
    get desktopId() { return desktopId; },
    get ownerProcessId() { return ownerProcessId; },
    get attachProcessId() { return attachProcessId; },
    get recovered() { return recovered; },
    get resumeArgv() { return resumeArgv; },
    get onRestart() { return onRestart; },
    get onOpenTerminal() { return onOpenTerminal; },
    queueInstead
  };

  const parts: ClaudeChatParts = {
    get link() { return link; },
    get stream() { return stream; },
    get prompts() { return prompts; },
    get controls() { return controls; },
    get recovery() { return recovery; }
  };

  const link: ClaudeProcessLink = createClaudeProcessLink(chat, parts);
  const stream = createClaudeStream(chat, parts);
  const prompts = createClaudePrompts(chat, parts);
  const controls = createClaudeControls(chat, parts);
  const recovery = createClaudeRecovery(chat, parts);

  const providerConfig: AiChatProviderConfig = {
    title: 'Claude Chat',
    agent: 'claude',
    assistantLabel: 'Claude',
    emptyStateText: 'Start a conversation with Claude.',
  };

  /** What is sent to a chat at rest goes into its queue. The queue shows it as a message once it is really sent. */
  function queueInstead(sess: AiChatSession, content: string, messageId: string | null) {
    if (messageId) sess.messages = sess.messages.filter((m) => m.id !== messageId);
    sess.isProcessing = false;
    void handleQueueMessage(sess, content, false);
  }

  /** `/resume` needs a host to ask and somewhere to open what it starts. */
  const canResume = $derived(!!sessionManagerId && !!onResumed && !!onShowConversation);
  const RESUME_COMMAND = { name: 'resume', description: 'Open an earlier conversation of this project: /resume [id, or words to search for]' };
  const slashCommands = $derived([
    ...(controls.offered?.commands ?? []).filter((c) => c.name !== RESUME_COMMAND.name).map((c) => ({
      name: c.name, description: c.description, input: c.argumentHint ? { hint: c.argumentHint } : null,
    })),
    ...(canResume ? [RESUME_COMMAND] : [])
  ]);

  /** Threads need a queue on the host, and somewhere to open their chat. */
  const canThread = $derived(queueState.queueSupported && !recovery.ended && onOpenThread != null);

  /** Text still being typed is checked too: only where the user asked for that, and never while Claude waits for an answer. */
  const hintsThreads = $derived(settingsStore.claudeThreadHint && canThread
    && queueState.queue.judge != null && queueState.queue.judge.mode !== 'off'
    && !session.pendingPermission && !session.pendingQuestion);

  async function newThread(what: { itemId: string } | { text: string }): Promise<boolean> {
    const target = queueTarget();
    return target ? askForThread(queueState, target, what, queueTarget) : false;
  }

  /** Alt+Enter. A refused one goes back in the composer. */
  async function handleNewThread(sess: AiChatSession, content: string) {
    const ok = await newThread({ text: content });
    if (!ok) putBackUnsent(sess, content);
  }

  // The daemon made a folder for a thread this window asked for: open its chat, at the model, effort and permission level
  // this one has now. The daemon adds the flags this chat was started with, which a reattached chat no longer knows.
  $effect(() => {
    void queueState.queue;
    untrack(() => {
      const chat = link.processId;
      if (!chat || !onOpenThread) return;
      for (const item of takeReadyThreads(queueState, !recovery.ended)) {
        onOpenThread({ threadOf: chat, threadItem: item.id, title: item.auto ?? chipLabel(item.text, 40) }, controls.argsForThread());
      }
    });
  });

  /** What Claude refuses prompts for, while its CLI is up and does nothing: the header says that instead of Ready. */
  const refuses = $derived.by((): ClaudePhase | null => {
    const refusal = queueState.queue.refusal;
    return refusal && session.isConnected && !session.isProcessing && !recovery.ended ? { phase: 'refuses', refusal } : null;
  });
  $effect(() => {
    const now = refuses;
    if (now) {
      queueState.saidRefusal = true;
      // Read, so that whatever else is written there while nothing runs gives way again.
      if (session.status !== claudePhaseText(now)) untrack(() => showPhase(session, now));
    } else if (queueState.saidRefusal) {
      queueState.saidRefusal = false;
      untrack(() => { if (session.isConnected && !session.isProcessing && !recovery.ended) showIdle(session); });
    }
  });

  // --- /resume: another conversation of this project, in a chat of its own. This one stays as it is, unless nothing was ever said in it. ---
  /** Where Claude works: the host says it. `folder` is only a guess before that, for it follows the terminal the chat was opened from. */
  const agentFolder = () => chatPlaces.get(session.sessionId)?.cwd ?? recovery.claudeCwd ?? cwd ?? folder;

  /** The open resume list: from whom it asks, and what the command named. */
  let resuming = $state.raw<({ from: AskingChat } & ResumeWanted) | null>(null);

  function openResumeList(what: ResumeWanted = {}): void {
    const here = agentFolder();
    if (!sessionManagerId) return;
    if (!here) {
      systemNote(session, 'The folder of this chat is not known yet, so its conversations cannot be listed. Try again in a moment.');
      return;
    }
    const argv = ['claude', ...buildClaudeSpawnArgs(controls.argsNow())];
    resuming = { from: { sessionManagerId, cwd: here, argv }, ...what };
  }

  /**
   * Started here, and nobody wrote in it: the resumed chat takes its place. One that was attached to is left alone, for its
   * messages may only not have been read.
   */
  function unused(): boolean {
    return nothingSaid() && !session.inputValue.trim() && session.attachments.items.length === 0;
  }

  /** Claude was started here and has been told nothing: another one in its place loses nothing. */
  function nothingSaid(): boolean {
    return !attachProcessId && !resumeArgv && !initialPrompt && !recovery.ended && !session.isProcessing
      && !session.messages.some((m) => m.role !== 'system') && queueState.queue.items.length === 0;
  }

  /** Extra folders are the one start option Claude Code cannot change while it runs: it is started again with them. */
  const extraFolders = $derived(controls.argsNow().flatMap((a, i, all) => (all[i - 1] === '--add-dir' ? [a] : [])));
  const canStartAnew = $derived(!!onRestart && session.isConnected && !session.init?.thread && nothingSaid());
  function startWith(folders: string[], from?: Element | null): void {
    if (!canStartAnew) return;
    const at = agentFolder();
    const kept = controls.argsNow().filter((a, i, all) => a !== '--add-dir' && all[i - 1] !== '--add-dir');
    onRestart?.({ args: [...kept, ...folders.flatMap((f) => ['--add-dir', f])], ...(at ? { cwd: at } : {}) }, { from });
  }

  function opened(chat: { chatProcessId: string; sessionManagerId?: string; cwd?: string }): void {
    onResumed?.(chat);
    if (unused()) onEnd?.();
  }

  function signIn(): void {
    const at = queueTarget();
    if (at) void signInToClaude(queueState, at);
  }

  function handleLocalCommand(content: string): boolean {
    // Claude Code has no /login in a chat; where it is wanted, it is the button.
    if (content.trim() === '/login' && queueState.queue.refusal?.why === 'signed-out') {
      signIn();
      return true;
    }
    const asked = canResume ? parseResumeCommand(content) : null;
    if (!asked) return false;
    openResumeList(asked);
    return true;
  }

  const onHost = (): ChatOnHost => ({ chat: 'claude', id: session.sessionId ?? attachProcessId ?? '', sessionManagerId });

  async function readChanges(signal: AbortSignal): Promise<ChatChanges> {
    const { pages, missing } = await readWholeRecord(onHost(), signal);
    return withMissing(pages.length > 0 ? await changesInClaudeRecord(pages, agentFolder()) : changesOfCalls(session.messages, agentFolder()), missing);
  }

  /** This chat's queue, as the daemon addresses it: its process, on its session manager. */
  function queueTarget(): ChatQueueTarget | null {
    return link.processId ? { kind: 'process', processId: link.processId, ...(sessionManagerId ? { sessionManagerId } : {}) } : null;
  }

  /** The subagent whose call waits for the user, by name and assignment. */
  const asker = $derived.by(() => {
    const by = subagentOf(session.messages, session.pendingPermission?.toolUseId)?.subagent;
    return by && [by.name, by.assignment].filter(Boolean).join(': ');
  });

  /** The thread whose changes are on screen. */
  let reviewing = $state<ChatThreadRow | null>(null);

  /** One op on the daemon's queue; its answer is the queue after it, or a refusal shown under the chips. */
  async function queueOp(op: ChatQueueOp): Promise<boolean> {
    const target = queueTarget();
    if (!target) return false;
    return runQueueOp(queueState, target, op, queueTarget);
  }

  /** Enter while a turn runs (queue), or Ctrl+Enter (Interrupt & send). A refused one goes back in the composer. */
  async function handleQueueMessage(sess: AiChatSession, content: string, interrupt: boolean) {
    if (!recovery.ended) link.endReplay();
    const ok = await queueOp({ op: interrupt ? 'interrupt' : 'add', text: content });
    if (!ok) putBackUnsent(sess, content);
  }

  function handleSendMessage(_sess: AiChatSession, content: string) {
    // The user spoke in this window: whatever the CLI says next answers it, so it is live.
    // (Not for a recovered transcript — there is no CLI to answer; the composer is disabled.)
    if (!recovered) link.endReplay();
    // The optimistic user message AiChat just appended: what a refusal of this prompt takes back.
    const last = _sess.messages[_sess.messages.length - 1];
    const messageId = last && last.role === 'user' && last.content === content ? last.id : null;
    if (recovery.rest) {
      queueInstead(_sess, content, messageId);
      return;
    }
    // A thread's result waits to go with this message, and only the daemon adds it: it sends the message, and says so
    // (`sent`), which is when the message is shown. A slash command is sent as typed; the result waits for the next one.
    if (messageId && queueState.queue.telling && !content.startsWith('/')) {
      _sess.messages = _sess.messages.filter((m) => m.id !== messageId);
      _sess.isProcessing = false;
      showPhase(_sess, { phase: 'ready' });
      const waits = queueState.queue.items.length > 0 || queueState.queue.paused != null;
      void handleQueueMessage(_sess, content, waits);
      return;
    }
    // Must be the stream-json user envelope — the CLI ignores plain text on stdin in this mode.
    link.sendPrompt(content, messageId);
  }
</script>

<AiChat
  {session}
  folder={agentFolder()}
  brief={link.brief}
  surfaceOwner={link.surfaceOwner}
  reattachFailure={link.reattachFailure}
  recoveredNotice={recovery.shownNotice}
  {desktopId}
  provider={providerConfig}
  onSetup={link.setup}
  onLoadOlder={() => addOlderPage(session, onHost(), stream.showOlder)}
  onReadChanges={readChanges}
  onSendMessage={handleSendMessage}
  {sessionManagerId}
  onQueueMessage={queueState.queueSupported && !recovery.ended ? handleQueueMessage : undefined}
  onNewThread={canThread ? handleNewThread : undefined}
  queuedCount={waitingCount(queueState.queue)}
  onAbortRequest={link.interruptTurn}
  onLocalCommand={handleLocalCommand}
  refuses={refuses !== null}
  {onClose}
  {onEnd}
  {onBackground}
  {onInsertCommand}
  {slashCommands}
>
  {#snippet headerRightExtra()}
    {#if canThread && queueState.queue.judge}
      <ThreadModePicker judge={queueState.queue.judge} onChoose={(text) => { void queueOp({ op: 'judgeMode', text }); }} />
    {/if}
    <button type="button" class="claude-handover-btn" data-testid="claude-open-terminal"
      disabled={!!recovery.openInTerminalReason}
      title={recovery.openInTerminalReason ?? 'Continue this conversation in a terminal (for /rewind, /login and the rest), then come back'}
      onclick={() => { void recovery.openInTerminal(); }}>Open in terminal</button>
    <ClaudeSettingControls {controls} />
  {/snippet}

  {#snippet belowMessages()}
    {#if recovery.confirmingStop}
      <div class="claude-handover-confirm" role="alertdialog" aria-label="Stop the turn?" data-testid="claude-handover-confirm">
        <span>Claude is answering. Stop the turn and continue in a terminal?</span>
        <button type="button" data-testid="claude-handover-confirm-stop" onclick={() => { void recovery.openInTerminal(true); }}>Stop and open</button>
        <button type="button" data-testid="claude-handover-confirm-cancel" onclick={() => recovery.cancelStop()}>Cancel</button>
      </div>
    {/if}
    {#if queueState.queue.refusal}
      <ChatRefusalNote refusal={queueState.queue.refusal} signIn={queueState.signIn}
        onSignIn={signIn}
        onCancelSignIn={() => { const at = queueTarget(); if (at) void cancelSignIn(queueState, at); }}
        onOp={(op) => { void queueOp(op); }} />
    {/if}
    <ChatQueue queue={queueState.queue} error={queueState.queueError} onOp={(op) => { void queueOp(op); }}
      onNewThread={canThread ? (itemId) => { void newThread({ itemId }); } : undefined}
      onShowThread={onShowThread ? (thread: ChatThreadRow) => onShowThread(thread.chatId) : undefined}
      onReviewThread={(thread: ChatThreadRow) => { reviewing = thread; }} />
    {#if hintsThreads}
      <ThreadHint target={queueTarget()} draft={session.inputValue} />
    {/if}
  {/snippet}

  {#snippet emptyExtra()}
    {#if canResume}
      <button type="button" class="claude-resume-entry" data-testid="claude-resume-entry" onclick={() => openResumeList()}>Resume an earlier conversation</button>
    {/if}
    {#if canStartAnew}
      <ClaudeExtraFolders folders={extraFolders} {sessionManagerId} from={agentFolder()} onChange={startWith} />
    {/if}
  {/snippet}

  {#snippet overlays()}
    {#if resuming && onResumed && onShowConversation}
      <ClaudeResumeList {...resuming} onClose={() => { resuming = null; }} onResumed={opened} onShow={onShowConversation} />
    {/if}
    {#if reviewing && queueTarget()}
      <ChatThreadDiff target={queueTarget()!} thread={reviewing} onClose={() => { reviewing = null; }} />
    {/if}
    <AskGuard asked={session.pendingPermission?.requestId ?? session.pendingQuestion?.requestId ?? null}>
      {#if session.pendingPermission}
        {@const refusal = prompts.refusalOf(session.pendingPermission.requestId)}
        {#key session.pendingPermission.requestId}
          <PermissionDialog
            request={session.pendingPermission}
            askedBy={asker}
            {sessionManagerId}
            planBefore={planBefore(session.messages, session.pendingPermission.toolUseId)}
            onAnswer={prompts.sendPermissionResponse}
            failure={refusal?.why}
            draft={refusal?.reason}
            onDismiss={prompts.dismissPrompt}
          />
        {/key}
      {/if}

      {#if session.pendingQuestion}
        {@const refusal = prompts.refusalOf(session.pendingQuestion.requestId)}
        {#key session.pendingQuestion.requestId}
          <QuestionDialog
            question={session.pendingQuestion}
            onSubmit={(content) => prompts.sendQuestionResponse(content)}
            onCancel={() => prompts.sendQuestionResponse(null)}
            failure={refusal?.why}
            draft={refusal?.draft}
            onDismiss={prompts.dismissPrompt}
          >
            {#snippet cost()}<AgentCacheNote agentId={link.surfaceOwner} />{/snippet}
          </QuestionDialog>
        {/key}
      {/if}
    </AskGuard>
  {/snippet}
</AiChat>

<style>
  .claude-handover-btn,
  .claude-resume-entry,
  .claude-handover-confirm button {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.4rem;
    font-size: 0.75rem;
    cursor: pointer;
  }

  .claude-handover-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .claude-handover-confirm {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin: 0 var(--spacing-sm) var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.85em;
  }

  .claude-handover-confirm span {
    flex: 1;
  }
</style>
