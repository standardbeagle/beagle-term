<script lang="ts">
  /**
   * One `/acp` agent chat on the phone, full screen: the same conversation the desktop chat shows, live — streamed
   * text and thinking, each turn's tool calls in one collapsed row, the plan, the agent's permission requests and
   * questions answered inline, its model and mode, Stop, and a prompt queue while a turn runs. Ended or recovered,
   * it reads back and offers Resume.
   *
   * Watched, never attached: the desktop window that holds the chat keeps it (chat-view.svelte.ts).
   */
  import AskGuard from '$lib/components/AskGuard.svelte';
  import { onMount, type Snippet } from 'svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import PromptCacheNote from '$lib/components/PromptCacheNote.svelte';
  import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
  import AcpQuestionCard from '$lib/components/AcpQuestionCard.svelte';
  import ChatTerminal from './ChatTerminal.svelte';
  import type { MobileTransport } from '../transport';
  import { createChatView } from '../chat-view.svelte';
  import { unsent } from '../unsent';
  import { agentName, chatActivity, MAX_PROMPT_CHARS, toolsSummary, type ChatTool } from '../chat-model';
  import type { OpenChat } from '../chats.svelte';
  import type { AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
  import { fitVisualViewport } from '../visual-viewport';

  interface Props {
    transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'>;
    target: OpenChat;
    /** Where the chat works, for the title (its project), when the list knew it. */
    where?: string | null;
    /** What a message to it costs as it rests. */
    promptCache?: PromptCacheRecord;
    onclose: () => void;
    /** Resume an ended chat over its conversation; absent, no Resume (the device may not start agents). */
    onresume?: () => Promise<string | null>;
    /** A slot under the settings for the chat's permission level (Ask, Accept edits, BeagleTerm reviews, Allow all), when one is offered. */
    permission?: Snippet<[{ chatId: string; via: string | null; disabled: boolean; level: AcpPermissionLevel; agent: string }]>;
    /** What stands above everything on the phone, this view included. */
    above?: Snippet;
  }

  let { transport, target, where = null, promptCache, onclose, onresume, permission, above }: Props = $props();

  // svelte-ignore state_referenced_locally
  const view = createChatView(transport, target);
  onMount(() => {
    view.start();
    return () => view.stop();
  });

  const chat = $derived(view.chat);
  const ring = $derived(chatActivity(chat, !view.watchError, view.now));
  const title = $derived(where ? `${agentName(chat.agent)} · ${where}` : agentName(chat.agent));

  // svelte-ignore state_referenced_locally
  let draft = $state(target.draft ?? '');
  let openTools = $state<Record<string, boolean>>({});
  let showThinking = $state(false);
  let showPlan = $state(false);
  let showSettings = $state(false);
  let resumeError = $state<string | null>(null);
  let resuming = $state(false);
  let listEl = $state<HTMLElement | null>(null);
  let stick = true;

  const planDone = $derived(chat.plan.filter((e) => e.status === 'completed').length);
  const queued = $derived(chat.busy || !!chat.question || chat.queue.length > 0);

  async function send(e?: Event): Promise<void> {
    e?.preventDefault();
    const text = draft;
    if (view.sending) return;
    if (!text.trim()) {
      if (view.held) await view.sendHeld();
      return;
    }
    if (await view.prompt(text)) draft = unsent(draft, text);
  }

  function onKey(e: KeyboardEvent): void {
    // Enter sends on a hardware keyboard; a phone's return key adds a line (enterkeyhint says "send" anyway).
    if (e.key === 'Enter' && !e.shiftKey && (e.ctrlKey || e.metaKey)) void send(e);
  }

  async function resume(): Promise<void> {
    if (!onresume || resuming) return;
    resuming = true;
    resumeError = await onresume();
    resuming = false;
  }

  const STATUS_ICON: Record<ChatTool['status'], string> = {
    pending: '○', in_progress: '◐', completed: '✓', failed: '✕', interrupted: '–'
  };

  function onScroll(): void {
    if (!listEl) return;
    stick = listEl.scrollHeight - listEl.scrollTop - listEl.clientHeight < 80;
  }

  // Follows the conversation while the user is at its end; leaves them where they are when they scrolled up.
  $effect(() => {
    void chat.items.length;
    void chat.thinking.length;
    const last = chat.items[chat.items.length - 1];
    void (last && 'text' in last ? last.text.length : 0);
    if (listEl && stick) listEl.scrollTop = listEl.scrollHeight;
  });
</script>

<section class="chat" use:fitVisualViewport data-testid="chat-view" data-chat-id={target.chatId} data-state={ring}
  data-busy={chat.busy || undefined} aria-label="Agent chat {title}">
  {@render above?.()}
  <header class="head">
    <button type="button" class="back" onclick={onclose} data-testid="chat-back" aria-label="Back to the chats">‹</button>
    <StateRing state={ring} still announce={false} />
    <h2 class="name">{title}</h2>
    {#if chat.permission === 'allow-all'}
      <!-- Never behind the settings: the agent runs anything without asking. -->
      <span class="allow-all" data-testid="chat-allow-all">Allow all</span>
    {/if}
    {#if chat.options.length || (permission && chat.permission)}
      <button type="button" class="tool-btn" aria-expanded={showSettings} onclick={() => (showSettings = !showSettings)}
        data-testid="chat-settings-toggle" aria-label="Model and settings">⚙</button>
    {/if}
  </header>

  {#if showSettings}
    <div class="settings" data-testid="chat-settings">
      {#each chat.options as opt (opt.id)}
        {#if opt.type === 'boolean'}
          <label class="setting bool">
            <input type="checkbox" checked={opt.currentValue === 'true'} disabled={chat.exited}
              onchange={(e) => void view.setOption(opt.id, String(e.currentTarget.checked))} data-testid="chat-setting-{opt.id}" />
            <span>{opt.name ?? opt.id}</span>
          </label>
        {:else}
          <label class="setting">
            <span>{opt.name ?? opt.id}</span>
            <select value={opt.currentValue ?? ''} disabled={chat.exited} data-testid="chat-setting-{opt.id}"
              onchange={(e) => void view.setOption(opt.id, e.currentTarget.value)}>
              {#each opt.options ?? [] as choice (choice.value)}
                <option value={choice.value}>{choice.group ? `${choice.group}: ` : ''}{choice.name ?? choice.value}</option>
              {/each}
            </select>
          </label>
        {/if}
      {/each}
      {#if permission && chat.permission}
        {@render permission({ chatId: target.chatId, via: target.via, disabled: chat.exited, level: chat.permission, agent: agentName(chat.agent) })}
      {/if}
    </div>
  {/if}

  {#if chat.skipsQuestions}
    <p class="banner" data-testid="chat-mode-warning">
      The agent is in its own mode “{chat.skipsQuestions}” and may act without asking. Change Mode in the settings to have it ask.
    </p>
  {/if}

  {#if view.watchError}
    <p class="banner" role="alert" data-testid="chat-watch-error">{view.watchError}</p>
  {/if}

  {#if chat.plan.length}
    <button type="button" class="plan-head" aria-expanded={showPlan} onclick={() => (showPlan = !showPlan)} data-testid="chat-plan">
      Plan <span class="muted">{planDone}/{chat.plan.length}</span>
    </button>
    {#if showPlan}
      <ol class="plan" data-testid="chat-plan-entries">
        {#each chat.plan as entry, i (i)}
          <li data-status={entry.status}>{entry.status === 'completed' ? '✓' : entry.status === 'in_progress' ? '◐' : '○'} {entry.content}</li>
        {/each}
      </ol>
    {/if}
  {/if}

  <div class="messages" bind:this={listEl} onscroll={onScroll} data-testid="chat-messages" aria-live="polite">
    {#if chat.replaying && !view.watchError}
      <p class="muted center">Loading the conversation…</p>
    {/if}
    {#if chat.dropped > 0}
      <p class="muted note">Earlier messages were not kept.</p>
    {/if}
    {#each chat.items as item (item.id)}
      {#if item.type === 'user'}
        <div class="msg user" data-testid="chat-user-message">{item.text}</div>
      {:else if item.type === 'assistant'}
        <div class="msg assistant" data-testid="chat-assistant-message" data-streaming={item.streaming || undefined}>{item.text}</div>
      {:else if item.type === 'system'}
        <div class="msg system" data-tone={item.tone} role={item.tone === 'error' ? 'alert' : undefined} data-testid="chat-system-message">{item.text}</div>
      {:else if item.type === 'terminal'}
        {#if chat.terminals[item.terminalId]}
          <ChatTerminal terminal={chat.terminals[item.terminalId]} live={!chat.replaying} onread={view.readTerminal} onstop={view.stopTerminal} />
        {/if}
      {:else}
        {@const s = toolsSummary(chat, item.toolIds)}
        <div class="tools" data-testid="chat-tools">
          <button type="button" class="tools-head" aria-expanded={!!openTools[item.id]}
            onclick={() => (openTools = { ...openTools, [item.id]: !openTools[item.id] })} data-testid="chat-tools-toggle">
            <span class="chev" aria-hidden="true">{openTools[item.id] ? '⌄' : '›'}</span>
            {s.count} tool {s.count === 1 ? 'call' : 'calls'}{s.failed ? ` · ${s.failed} failed` : ''}{#if s.running}{' · '}<span class="running">{s.running.title}</span>{/if}
          </button>
          {#if openTools[item.id]}
            <ul class="tool-list">
              {#each item.toolIds as id (id)}
                {#if chat.tools[id]}
                  <li data-status={chat.tools[id].status} data-testid="chat-tool">
                    <span class="st" aria-label={chat.tools[id].status}>{STATUS_ICON[chat.tools[id].status]}</span>{chat.tools[id].title}
                  </li>
                {/if}
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
    {/each}
    {#if chat.thinking}
      <button type="button" class="thinking" aria-expanded={showThinking} onclick={() => (showThinking = !showThinking)} data-testid="chat-thinking">
        Thinking…{#if showThinking}<span class="thought">{chat.thinking.slice(-1200)}</span>{/if}
      </button>
    {/if}
  </div>

  <AskGuard asked={chat.question?.requestId ?? null}>
    {#if chat.question}
      <div class="question" data-testid="chat-question" data-request-id={chat.question.requestId}>
        {#if chat.question.elicitation}
          {#key chat.question.requestId}
            <AcpQuestionCard elicitation={chat.question.elicitation} failure={chat.question.failure} draft={chat.question.draft}
              onAnswer={(action, content) => void view.answer(null, { action, ...(content ? { content } : {}) })}
              onCancel={() => void view.answer(null)}>
              {#snippet cost()}<PromptCacheNote record={promptCache} now={view.now} />{/snippet}
            </AcpQuestionCard>
          {/key}
        {:else}
          <p class="q-title">{chat.question.title}</p>
          {#if chat.question.reason}<p class="muted" data-testid="chat-review-reason">BeagleTerm asks because: {chat.question.reason}</p>{/if}
          {#if chat.question.failure}<p class="error" role="alert">{chat.question.failure}</p>{/if}
          <div class="q-options">
            {#each chat.question.options as o (o.optionId)}
              <button type="button" class="q-option" data-kind={o.kind} onclick={() => void view.answer(o.optionId)}
                data-testid="chat-permission-option" data-option-id={o.optionId}>{o.name ?? o.optionId}</button>
            {/each}
            {#if !chat.question.options.length}
              <button type="button" class="q-option" onclick={() => void view.answer(null)} data-testid="chat-permission-cancel">Dismiss</button>
            {/if}
          </div>
        {/if}
      </div>
    {/if}
  </AskGuard>

  {#if view.actionError}
    <div class="status" role="alert" data-testid="chat-error">
      <span>{view.actionError}</span>
      <button type="button" class="link" onclick={() => view.dismissError()} aria-label="Dismiss">✕</button>
    </div>
  {/if}

  {#if chat.queue.length}
    <ul class="queue" aria-label="Queued prompts" data-testid="chat-queue">
      {#each chat.queue as q (q.promptId)}
        <li data-testid="chat-queued">
          <span class="q-text">{q.text}</span>
          <button type="button" class="link" onclick={() => view.unqueue(q.promptId)} aria-label="Remove from the queue">✕</button>
        </li>
      {/each}
    </ul>
  {/if}

  {#if chat.exited}
    <div class="ended" data-testid="chat-ended">
      <p class="muted">
        {chat.closed ? 'This chat was closed.' : chat.recovered
          ? 'Saved record from before restart: the agent ended when its computer’s background service restarted.'
          : 'The agent has ended.'}
      </p>
      {#if onresume && !chat.closed}
        <button type="button" class="primary" disabled={resuming} onclick={() => void resume()} data-testid="chat-resume">
          {resuming ? 'Resuming…' : 'Resume'}
        </button>
      {/if}
      {#if resumeError}<p class="error" role="alert" data-testid="chat-resume-error">{resumeError}</p>{/if}
    </div>
  {:else if view.canPrompt}
    <PromptCacheNote record={chat.busy ? undefined : promptCache} now={view.now} />
    <form class="composer" onsubmit={(e) => void send(e)}>
      <textarea bind:value={draft} rows="2" maxlength={MAX_PROMPT_CHARS} enterkeyhint="send" onkeydown={onKey}
        placeholder={queued ? 'Queue a prompt for when it finishes' : `Message ${agentName(chat.agent)}`}
        aria-label="Prompt" data-testid="chat-input"></textarea>
      <div class="actions">
        {#if chat.busy}
          <button type="button" class="stop" disabled={view.stopping} onclick={() => void view.cancel()} data-testid="chat-stop">
            {view.stopping ? 'Stopping…' : 'Stop'}
          </button>
        {/if}
        <button type="submit" class="primary" disabled={(!draft.trim() && !view.held) || view.sending || chat.replaying} data-testid="chat-send">
          {queued && !view.held ? 'Queue' : 'Send'}
        </button>
      </div>
    </form>
  {/if}
</section>

<style>
  .allow-all {
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--intent-warning, #b45309);
    color: var(--bg-primary);
    font-size: 12px;
    font-weight: 700;
    white-space: nowrap;
  }

  .chat {
    position: fixed;
    inset: 0;
    z-index: 20;
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: calc(8px + env(safe-area-inset-top)) calc(8px + env(safe-area-inset-right))
      calc(8px + env(safe-area-inset-bottom)) calc(8px + env(safe-area-inset-left));
    background: var(--surface-base);
    color: var(--text-primary);
  }

  .head {
    display: flex;
    align-items: center;
    gap: 8px;
    flex: none;
  }

  .back {
    min-width: 44px;
    min-height: 44px;
    border: none;
    background: transparent;
    color: var(--accent);
    font-size: 28px;
    line-height: 1;
  }

  .name {
    font-size: 17px;
    font-weight: 650;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    margin-right: auto;
  }

  .tool-btn {
    min-width: 44px;
    min-height: 44px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font-size: 18px;
  }

  .settings {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 10px;
    border-radius: 12px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
    flex: none;
  }

  .setting {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    font-size: 15px;
  }

  .setting select {
    min-height: 40px;
    max-width: 60%;
    font: inherit;
    font-size: 16px;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 8px;
  }

  .setting.bool {
    justify-content: flex-start;
  }

  .banner,
  .status {
    padding: 10px 12px;
    border-radius: 10px;
    background: color-mix(in srgb, var(--intent-error) 14%, transparent);
    color: var(--text-primary);
    font-size: 14px;
    display: flex;
    gap: 8px;
    align-items: center;
    flex: none;
  }

  .status span {
    flex: 1;
  }

  .plan-head {
    align-self: flex-start;
    min-height: 36px;
    padding: 0 12px;
    border-radius: 18px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 14px;
    flex: none;
  }

  .plan {
    margin: 0;
    padding: 8px 12px 8px 28px;
    font-size: 14px;
    max-height: 30vh;
    overflow: auto;
    flex: none;
  }

  .plan li[data-status='completed'] {
    color: var(--text-muted);
    text-decoration: line-through;
  }

  .messages {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 4px 2px;
    -webkit-overflow-scrolling: touch;
  }

  .msg {
    padding: 10px 12px;
    border-radius: 14px;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font-size: 15px;
    line-height: 1.45;
    max-width: 92%;
  }

  .msg.user {
    align-self: flex-end;
    background: color-mix(in srgb, var(--accent) 22%, var(--surface-raised));
  }

  .msg.assistant {
    align-self: flex-start;
    background: var(--surface-raised);
    border: 1px solid var(--border);
  }

  .msg.system {
    align-self: center;
    font-size: 13px;
    color: var(--text-muted);
    background: transparent;
  }

  .msg.system[data-tone='error'] {
    color: var(--intent-error);
  }

  .tools {
    align-self: stretch;
  }

  .tools-head,
  .thinking {
    width: 100%;
    min-height: 40px;
    text-align: left;
    padding: 6px 10px;
    border-radius: 10px;
    border: 1px dashed var(--border);
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: 14px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .thinking {
    white-space: normal;
    font-style: italic;
  }

  .thought {
    display: block;
    white-space: pre-wrap;
    margin-top: 6px;
    font-style: normal;
  }

  .running {
    color: var(--text-primary);
  }

  .chev {
    display: inline-block;
    width: 14px;
  }

  .tool-list {
    list-style: none;
    margin: 4px 0 0;
    padding: 0 0 0 14px;
    font-size: 14px;
  }

  .tool-list li {
    padding: 3px 0;
    overflow-wrap: anywhere;
  }

  .tool-list li[data-status='failed'] {
    color: var(--intent-error);
  }

  .st {
    display: inline-block;
    width: 18px;
    color: var(--text-muted);
  }

  .question {
    flex: none;
    padding: 12px;
    border-radius: 14px;
    border: 2px solid var(--intent-warning, var(--accent));
    background: var(--surface-raised);
    max-height: 50vh;
    overflow: auto;
  }

  .q-title {
    /* A terminal's question names its folder and variables on lines of their own. */
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    margin: 0 0 10px;
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .q-options {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .q-option {
    min-height: 44px;
    padding: 0 14px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
  }

  .q-option[data-kind^='allow'] {
    background: var(--accent);
    color: var(--text-on-accent, #fff);
    border-color: transparent;
  }

  .queue {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 4px;
    flex: none;
    max-height: 22vh;
    overflow: auto;
  }

  .queue li {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 10px;
    border-radius: 10px;
    background: var(--surface-raised);
    font-size: 14px;
  }

  .q-text {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .q-text::before {
    content: 'Queued · ';
    color: var(--text-muted);
  }

  .composer {
    display: flex;
    gap: 8px;
    align-items: flex-end;
    flex: none;
  }

  .composer textarea {
    flex: 1;
    min-height: 48px;
    max-height: 30vh;
    resize: none;
    padding: 10px 12px;
    border-radius: 14px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 16px;
  }

  .actions {
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .primary,
  .stop {
    min-height: 44px;
    min-width: 72px;
    padding: 0 14px;
    border-radius: 12px;
    border: none;
    font: inherit;
    font-weight: 600;
  }

  .primary {
    background: var(--accent);
    color: var(--text-on-accent, #fff);
  }

  .primary:disabled {
    opacity: 0.5;
  }

  .stop {
    background: color-mix(in srgb, var(--intent-error) 80%, transparent);
    color: #fff;
  }

  .ended {
    flex: none;
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 8px;
    text-align: center;
  }

  .link {
    min-width: 36px;
    min-height: 36px;
    border: none;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
  }

  .muted {
    color: var(--text-muted);
  }

  .center,
  .note {
    text-align: center;
    font-size: 14px;
  }

  .error {
    color: var(--intent-error);
    font-size: 14px;
  }
</style>
