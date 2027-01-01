<script lang="ts">
  /**
   * Where the user writes to an agent: the message box with its attached files and "/" suggestions, and the chat's keys
   * (Enter, Escape, Ctrl+C), which the whole chat hands here because the box is disabled while a turn runs.
   */
  import { flushSync, tick, untrack } from 'svelte';
  import { getChatPaneControls } from '../chat-pane-context';
  import { expandOneShot, oneShotCommands } from '$lib/utils/chat-one-shots';
  import { isComposing } from '$lib/utils/approval-keyboard';
  import { resolveChatEscapeAction, resolveChatCtrlC, SECOND_PRESS_MS } from '$lib/utils/chat-escape';
  import { messageBoxKeyboard } from '$lib/utils/message-box-keyboard';
  import { composerSendAction } from '$lib/stores/chat-queue';
  import ChatAttachmentList from './ChatAttachmentList.svelte';
  import ComposerSuggestions, { type Suggestion } from './ComposerSuggestions.svelte';
  import { attachToChat, messageWithFiles } from '$lib/stores/chat-attachments.svelte';
  import { completeFiles, fileMention, nameFile } from '$lib/stores/chat-file-complete';
  import { chatDraft, hostDrafts, MAX_DRAFT_CHARS, type ChatDraft } from '$lib/stores/chat-drafts';
  import { createPromptHistory, promptWalk, searchPrompts, type PromptHistory } from '$lib/stores/chat-prompt-history';
  import { hostKeyOfRoute } from '$lib/stores/host-links.svelte';
  import { count } from '$lib/utils/formats.svelte';
  import AgentCacheNote from '../AgentCacheNote.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';

  /** A word typed fast is one question. */
  const FILES_AFTER_MS = 80;

  interface Props {
    session: AiChatSession;
    /** The agent's name, for the box's label. */
    title: string;
    /** The whole chat's element: it takes the keyboard while the box is disabled. */
    chatRoot: HTMLElement | undefined;
    /** Ends the running turn (the shell's Stop). */
    onStop: () => void;
    /** The user put the keyboard in the box. */
    onUserHere: () => void;
    /** The agent has a `/compact` of its own. */
    canCompact: boolean;
    /** The chat's id in its host's list of paused agents. */
    promptCacheId: string | null;
    // The rest is the provider's, as AiChat documents it.
    onSendMessage: (session: AiChatSession, content: string) => void;
    onAbortRequest?: (session: AiChatSession) => string | null | void;
    onQueueMessage?: (session: AiChatSession, content: string, interrupt: boolean) => void;
    onNewThread?: (session: AiChatSession, content: string) => void;
    onClose?: () => void;
    onEnd?: () => void;
    onBackground?: () => void;
    onLocalCommand?: (content: string) => boolean;
    sessionManagerId?: string;
    /** The agent's folder: `@` offers its files. Null while it is not known. */
    folder: string | null;
    /** Nothing can be written in this chat, ever. */
    readOnly: boolean;
    slashCommands: { name: string; description?: string; input?: { hint?: string } | null }[];
  }

  let {
    session, title, chatRoot, onStop, onUserHere, canCompact, promptCacheId,
    onSendMessage, onAbortRequest, onQueueMessage, onNewThread,
    onClose, onEnd, onBackground, onLocalCommand, slashCommands, sessionManagerId, folder, readOnly
  }: Props = $props();

  // Set when the chat is a desktop process's pane (ChatPaneSlot); absent in any other host.
  const pane = getChatPaneControls();

  let inputRef = $state<HTMLTextAreaElement>();

  /** Puts the keyboard in the box. False when it cannot take it: mid-turn it is disabled. */
  export function focusInput(): boolean {
    if (!inputRef || inputRef.disabled) return false;
    inputRef.focus();
    return true;
  }

  /**
   * Commands the SHELL answers, never sent to the agent. Exact matches only, so an agent's own
   * slash command that merely starts the same way still reaches it.
   */
  function runLocalCommand(content: string): boolean {
    if (onLocalCommand?.(content)) {
      session.inputValue = '';
      return true;
    }
    if (!pane) return false;
    if (/^\/term(inal)?-?here$|^\/term$/i.test(content)) {
      session.inputValue = '';
      pane.openTerminalBeside();
      return true;
    }
    return false;
  }

  /** The agent's own compaction, asked for as the user would. */
  export function compact() {
    if (session.isProcessing || !session.isConnected) return;
    const draft = session.inputValue;
    session.inputValue = '/compact';
    void sendMessage(false, false, false);
    // The button borrowed the composer: what was being typed there is still the user's.
    session.inputValue = draft;
  }

  const attachments = $derived(session.attachments);

  // --- what is written and not sent (chat-drafts) -------------------------------------------------
  let draft: ChatDraft | null = null;
  /** The id this box's text was last kept under: a chat that is bound anew takes it along. Plain: read by the next binding. */
  let keptAs: string | null = null;
  $effect(() => {
    const id = session.sessionId;
    if (!id || readOnly) return;
    const from = [keptAs, untrack(() => session.init?.restartOf)].find((f) => typeof f === 'string' && f !== id) as string | undefined;
    keptAs = id;
    const mine = draft = chatDraft(hostDrafts, id, { text: untrack(() => session.inputValue), from }, (text) => {
      session.inputValue = text;
      flushSync();
    });
    return () => {
      // A restart closes the session too, and keeps what the user has in it (restartChat).
      mine.stop(session.closing && !session.attachments.kept);
      draft = null;
    };
  });
  $effect(() => { const text = session.inputValue; draft?.holds(text); });

  // --- earlier prompts (chat-prompt-history) ------------------------------------------------------
  const host = $derived(hostKeyOfRoute(sessionManagerId));
  let history: PromptHistory | null = null;
  const walk = promptWalk(() => history?.list ?? []);
  $effect(() => {
    if (!host || !folder) return;
    const reading = new AbortController();
    history = createPromptHistory(host, folder);
    void history.load(reading.signal);
    return () => { reading.abort(); history = null; };
  });

  /** The earlier prompt in the box, as it was: nobody is typing a command or a file name in it, so no list takes the arrows. */
  let recalled = $state<string | null>(null);
  const untouched = $derived(recalled !== null && session.inputValue === recalled);

  /** The prompts searched while the search is open: the box's text is what they are searched for. */
  let searched = $state.raw<readonly string[] | null>(null);

  async function openSearch() {
    if (!history) return;
    const from = history;
    searched = from.list;
    await from.load(new AbortController().signal);
    if (searched && history === from) searched = from.list;
  }

  /** The arrows and Ctrl+R. True when the key was one for the earlier prompts. */
  function historyKey(e: KeyboardEvent): boolean {
    if (e.ctrlKey && !e.altKey && !e.metaKey && !e.shiftKey && e.key.toLowerCase() === 'r') {
      e.preventDefault(); // the browser's reload
      if (searched) searched = null; else void openSearch();
      return true;
    }
    if ((e.key !== 'ArrowUp' && e.key !== 'ArrowDown') || e.ctrlKey || e.altKey || e.metaKey || e.shiftKey || !inputRef) return false;
    const older = e.key === 'ArrowUp';
    // Where the walk left the caret, or on the edge: anywhere else the arrow moves within the text.
    const { selectionStart: from, selectionEnd: to, value } = inputRef;
    if (from !== to || (to !== value.length && (!older || value.slice(0, to).includes('\n')))) return false;
    const shown = older ? walk.older(session.inputValue) : walk.newer(session.inputValue);
    if (shown === null) return false;
    e.preventDefault();
    recalled = shown;
    void put(shown);
    return true;
  }

  /** Puts a text in the box, with the caret behind it. */
  async function put(text: string, at = text.length) {
    session.inputValue = text;
    inputRef?.focus();
    await tick();
    inputRef?.setSelectionRange(at, at);
    handleInput();
  }

  function sent(prompt: string) {
    searched = null;
    walk.reset();
    if (prompt) void history?.add(prompt);
  }
  let filePicker: HTMLInputElement;

  /**
   * @param modifier Ctrl/Cmd held: Interrupt & send, for a provider with a queue.
   * @param newThread Alt held: its own thread.
   * @param withFiles False for a command the shell sends itself: the attached files are the user's next message's.
   */
  async function sendMessage(modifier = false, newThread = false, withFiles = true) {
    const typed = session.inputValue.trim();
    if (typed && runLocalCommand(typed)) return;
    const hasFiles = withFiles && attachments.items.length > 0;
    if ((!typed && !hasFiles) || !session.sessionId) return;
    if (session.isProcessing && !openDuringTurn) return;
    if (hasFiles && attachments.blocked) {
      attachments.note = attachments.blocked;
      return;
    }
    // What the shell sends itself is not the user's to walk back to.
    const prompt = withFiles ? typed : '';
    const content = hasFiles ? messageWithFiles(typed, attachments.take() ?? []) : typed;
    if (onQueueMessage) {
      const action = composerSendAction(session.isProcessing, modifier, newThread && onNewThread != null);
      if (action === 'thread') {
        session.inputValue = '';
        sent(prompt);
        onNewThread!(session, content);
        return;
      }
      if (action !== 'send') {
        session.inputValue = '';
        sent(prompt);
        onQueueMessage(session, content, action === 'interrupt');
        return;
      }
    }
    if (session.isProcessing) return;
    const oneShot = expandOneShot(content, slashCommands);
    if (oneShot?.kind === 'empty') {
      // Nothing to work on: say so where the user is typing, and keep what they typed.
      session.updateStatus(oneShot.message, session.lastResponse);
      return;
    }

    // A new turn: from here the agent's output is about THIS prompt, not a stopped one.
    session.beginTurn();

    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'user',
      content: content,
      timestamp: new Date()
    }];

    session.inputValue = '';
    sent(prompt);
    session.isProcessing = true;
    session.updateStatus('Thinking...', session.lastResponse);
    // A one-shot template (/summarize, /explain, ...) is shown as typed and sent expanded.
    onSendMessage(session, oneShot?.kind === 'prompt' ? oneShot.prompt : content);
  }

  function handleKeyDownInner(event: KeyboardEvent) {
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      sendMessage(event.ctrlKey || event.metaKey, event.altKey);
    }
    if (event.key === 'Escape') {
      // Held down is one press: neither the second one, nor a stop and then the way out.
      if (event.repeat) return;
      // resolveChatEscapeAction: abort > background > close. A processing turn with no
      // interrupt behind it (a provider that passes no onAbortRequest) must background, never
      // close: closing kills the agent and forgets its transcript, so one "get me out"
      // keystroke would destroy running work.
      switch (resolveChatEscapeAction(session.isProcessing, onAbortRequest != null, onBackground != null, asked === 'Escape')) {
        case 'abort':
          // Through the shell's stop, so Escape gets the same confirmation deadline as the button.
          onStop();
          break;
        case 'background':
          if (pane) pane.leave();
          else onBackground?.();
          break;
        case 'arm':
          ask('Escape');
          break;
        default:
          disarm();
          // A chat on a pane never ends its agent on Escape: it leaves for the terminal (the other
          // pane, or the process it came from). Closing stays the ✕'s deliberate act.
          if (pane) pane.leave();
          else onClose?.();
      }
    }
  }

  /** The key pressed once in an idle chat; the same one again within the window leaves the chat, or ends the agent. */
  let asked = $state<'Escape' | 'Ctrl+C' | null>(null);
  let askedTimer: ReturnType<typeof setTimeout> | null = null;

  /** Any other key in the chat takes the first press back. */
  export function disarm() {
    if (askedTimer) clearTimeout(askedTimer);
    askedTimer = null;
    asked = null;
  }

  function ask(key: 'Escape' | 'Ctrl+C') {
    disarm();
    asked = key;
    askedTimer = setTimeout(() => { askedTimer = null; asked = null; flushSync(); }, SECOND_PRESS_MS);
  }

  $effect(() => () => { if (askedTimer) clearTimeout(askedTimer); });

  function hasSelectedText(): boolean {
    if (inputRef && document.activeElement === inputRef && inputRef.selectionStart !== inputRef.selectionEnd) return true;
    const sel = typeof window !== 'undefined' ? window.getSelection() : null;
    return !!sel && !sel.isCollapsed && sel.toString() !== '';
  }

  /**
   * Keys for the whole chat, not only its input: the input is disabled while a turn runs, so a
   * handler on it alone could never stop one. Ctrl+C (resolveChatCtrlC) and Ctrl+O (all the work opened or folded, as
   * in Claude's own terminal) everywhere; Escape here
   * only when the input did not already answer it.
   */
  export function handleChatKeydown(event: KeyboardEvent) {
    if (event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && event.key.toLowerCase() === 'o') {
      event.preventDefault();
      event.stopPropagation();
      session.toggleAllFolds();
      return;
    }
    const ctrlC = event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && event.key.toLowerCase() === 'c';
    if (ctrlC) {
      const action = resolveChatCtrlC({
        hasSelection: hasSelectedText(),
        isProcessing: session.isProcessing,
        hasInput: session.inputValue !== '',
        armed: asked === 'Ctrl+C'
      });
      if (action === 'copy') return;
      event.preventDefault();
      event.stopPropagation();
      if (event.repeat) return;
      switch (action) {
        case 'abort': disarm(); onStop(); break;
        case 'clear': disarm(); session.inputValue = ''; handleInput(); break;
        case 'arm': ask('Ctrl+C'); break;
        case 'exit': disarm(); (onEnd ?? onClose)?.(); break;
      }
      return;
    }
    // Ctrl pressed anew for the second Ctrl+C is a keydown of its own: a lone modifier keeps the first press.
    const loneModifier = ['Control', 'Shift', 'Alt', 'Meta'].includes(event.key);
    if (asked && !loneModifier && event.key !== asked) disarm();
    if (event.key === 'Escape' && event.target !== inputRef) handleKeyDownInner(event);
  }

  const keyboard = $derived(inputRef && chatRoot ? messageBoxKeyboard(inputRef, chatRoot) : null);
  $effect(() => {
    const [now, closed] = [keyboard, inputDisabled];
    untrack(() => (closed ? now?.closed() : now?.opened()));
  });

  function handleInput() {
    noteCaret();
    if (plainAt !== null && session.inputValue[plainAt] !== '@') plainAt = null;
  }

  // As high as its text, whoever put it there or took it away: the user, a sent message, a kept draft.
  $effect(() => {
    const empty = !session.inputValue;
    if (!inputRef) return;
    inputRef.style.height = 'auto';
    // Empty is one line (`rows`), never measured: the browser can report two lines for an empty box.
    if (!empty) inputRef.style.height = Math.min(inputRef.scrollHeight, 200) + 'px';
  });

  // No focus on mount: every mount used to take the keyboard — each chat a restore brought back,
  // and a chat an agent opened while the user typed in a terminal. Focus comes only from a
  // request, which only the user's own actions make.

  /** The composer stays open during a turn: the provider queues what is sent. */
  const openDuringTurn = $derived(onQueueMessage != null);

  const inputDisabled = $derived(
    !session.isConnected || (session.isProcessing && !openDuringTurn)
  );

  const placeholder = $derived(
    session.isProcessing && !openDuringTurn
      ? 'Waiting for response...'
      : session.isProcessing && onQueueMessage
        ? 'Enter queues \u00b7\u00a0Ctrl+Enter interrupts and sends'   // a narrow box breaks before the dot and shows "Enter queues"
        : `Type a message...`
  );

  const sendDisabled = $derived(
    (!session.inputValue.trim() && !attachments.items.length) || inputDisabled || attachments.blocked !== null
  );

  // --- slash command autocomplete -------------------------------------------------------------
  // Active only while the input is a leading "/word" with no space yet: once the user types an
  // argument the command is chosen, and a popover that keeps interrupting is worse than none.
  const slashQuery = $derived.by(() => {
    const v = session.inputValue ?? '';
    const m = untouched ? null : /^\/([\w:-]*)$/.exec(v);
    return m ? m[1].toLowerCase() : null;
  });

  // The agent's own commands, then BeagleTerm's one-shot templates it does not answer itself.
  const allSlashCommands = $derived([...slashCommands, ...oneShotCommands(slashCommands)]);

  const slashMatches = $derived.by(() => {
    if (slashQuery === null || allSlashCommands.length === 0) return [];
    return allSlashCommands
      .filter((c) => c.name.toLowerCase().includes(slashQuery))
      .sort((a, b) => {
        const ap = a.name.toLowerCase().startsWith(slashQuery) ? 0 : 1;
        const bp = b.name.toLowerCase().startsWith(slashQuery) ? 0 : 1;
        return ap - bp || a.name.localeCompare(b.name);
      })
      .slice(0, 8);
  });

  // Trailing space when the command takes an argument, so the user keeps typing rather than having to clear a
  // selection first.
  const slashSuggestions = $derived(slashMatches.map((c): Suggestion => ({
    label: '/' + c.name, hint: c.input?.hint, description: c.description, text: '/' + c.name + (c.input ? ' ' : '')
  })));

  let suggestions = $state<ComposerSuggestions>();

  // --- @file ------------------------------------------------------------------------------------
  let caret = $state(0);
  const noteCaret = () => { caret = inputRef?.selectionEnd ?? 0; };
  /** Where the user said Escape to the files: that `@` stays a plain one. */
  let plainAt = $state<number | null>(null);
  const mention = $derived.by(() => {
    const found = folder && !untouched ? fileMention(session.inputValue, caret) : null;
    return found && found.at !== plainAt ? found : null;
  });
  const query = $derived(mention?.query ?? null);
  let found = $state.raw<{ query: string; files: string[]; note: string | null } | null>(null);
  $effect(() => {
    const [name, cwd] = [query, folder];
    if (name === null || !cwd) { found = null; return; }
    const asking = new AbortController();
    const timer = setTimeout(async () => {
      const answer = await completeFiles({ sessionManagerId, cwd }, name, asking.signal);
      if (asking.signal.aborted) return;
      found = answer.ok
        ? { query: name, files: answer.value.files ?? [], note: answer.value.truncated ? 'This folder has more files than are looked at here' : null }
        : { query: name, files: [], note: `The files cannot be listed: ${answer.error.message}` };
      flushSync();
    }, FILES_AFTER_MS);
    return () => { clearTimeout(timer); asking.abort(); };
  });
  // While the answer to the next letter is on its way, what it cannot mean any more is not offered: Enter would take it.
  const files = $derived.by((): Suggestion[] => {
    if (!mention || !found) return [];
    const typed = mention.query.toLowerCase();
    // Named in full: nothing is left to offer.
    if (found.files.includes(mention.query)) return [];
    return found.files.map((file) => ({ file, guess: !file.toLowerCase().includes(typed.replace(/^\.\//, '')) }))
      .filter(({ guess }) => !guess || found!.query === mention!.query)
      .map(({ file, guess }) => ({ label: file, guess, text: nameFile(session.inputValue, caret, mention!, file).text }));
  });

  async function takeFile(item: Suggestion) {
    const named = nameFile(session.inputValue, caret, mention!, item.label);
    await put(named.text, named.caret);
  }

  const earlier = $derived(searched ? searchPrompts(searched, session.inputValue).slice(0, 8) : []);

  function takeCommand(item: Suggestion) {
    session.inputValue = item.text;
    inputRef?.focus();
  }
</script>

<svelte:window onpagehide={() => draft?.flush()} />
{#if searched}
  <ComposerSuggestions bind:this={suggestions} name="Earlier prompts" search typed={session.inputValue}
    items={earlier.map((prompt) => ({ label: prompt.replace(/\s+/g, ' ').slice(0, 200), text: prompt }))}
    note={earlier.length ? 'Earlier prompts in this folder · type to search · Escape closes' : 'No earlier prompt in this folder has these words'}
    onTake={(item) => { searched = null; recalled = item.text; void put(item.text); }} onDismiss={() => { searched = null; }} />
{:else if mention}
  <ComposerSuggestions bind:this={suggestions} name="Files" items={files} note={found?.note} typed={session.inputValue}
    onTake={takeFile} onDismiss={() => { plainAt = mention.at; }} />
{:else}
  <ComposerSuggestions bind:this={suggestions} name="Agent commands" items={slashSuggestions} typed={session.inputValue}
    onTake={takeCommand} onDismiss={() => { session.inputValue = ''; }} />
{/if}

{#if asked}
  <div class="again-hint" data-testid={asked === 'Escape' ? 'chat-escape-hint' : 'chat-ctrl-c-hint'} role="status">
    {asked === 'Escape' ? `Press Escape again to leave the chat${session.isConnected ? ' (the agent keeps running)' : ''}` : 'Press Ctrl+C again to exit (ends the agent)'}
  </div>
{/if}
{#if session.isConnected && !session.isProcessing}
  <AgentCacheNote agentId={promptCacheId} forMessage inset onCompact={canCompact ? compact : undefined} />
{/if}
<ChatAttachmentList {attachments} />
{#if session.inputValue.length > MAX_DRAFT_CHARS}
  <div class="again-hint" role="status">Long message: only its first {count(MAX_DRAFT_CHARS)} characters are kept if you close the window before you send it</div>
{/if}
<div class="input-area">
  <input bind:this={filePicker} type="file" multiple hidden data-testid="chat-attach-input"
    onchange={() => { attachToChat(session, [...(filePicker.files ?? [])], 0); filePicker.value = ''; inputRef?.focus(); }} />
  <button
    type="button"
    class="attach-btn"
    data-testid="chat-attach"
    aria-label="Attach files"
    title="Attach files (or paste or drop them here)"
    disabled={!session.isConnected}
    onclick={() => filePicker.click()}
  >
    <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      <path d="M21 11.5l-8.8 8.8a5.6 5.6 0 0 1-8-8l9-9a3.8 3.8 0 0 1 5.4 5.4l-9 9a1.9 1.9 0 0 1-2.7-2.7l8.2-8.2" />
    </svg>
  </button>
  <textarea
    bind:this={inputRef}
    bind:value={session.inputValue}
    oninput={handleInput}
    onselect={noteCaret}
    onkeyup={noteCaret}
    onclick={noteCaret}
    onfocus={() => { keyboard?.focused(); onUserHere(); }}
    onblur={(e) => { draft?.flush(); keyboard?.blurred(e.relatedTarget); }}
    onkeydown={(e) => { if (!isComposing(e) && !suggestions?.handleKey(e) && !historyKey(e)) handleKeyDownInner(e); }}
    placeholder={placeholder}
    aria-label="Message {title}"
    disabled={inputDisabled}
    rows="1"
  ></textarea>
  <button
    type="button"
    class="send-btn"
    aria-label={session.isProcessing && onQueueMessage ? 'Queue the message' : 'Send the message'}
    onclick={() => sendMessage()}
    disabled={sendDisabled}
    title={attachments.blocked ?? (session.isProcessing && onQueueMessage ? 'Queue (Enter) · Interrupt and send (Ctrl+Enter)' : 'Send (Enter)')
      + (onNewThread ? ' · New thread (Alt+Enter)' : '')}
  >
    {#if session.isProcessing && !openDuringTurn}
      <span class="spinner"></span>
    {:else}
      &#10148;
    {/if}
  </button>
</div>

<style>
  .again-hint {
    padding: 2px 12px;
    font-size: calc(11 * var(--px));
    color: var(--text-muted);
  }

  .input-area {
    display: flex;
    gap: var(--spacing-sm);
    padding: var(--spacing-md);
    background: var(--bg-secondary);
    border-top: 1px solid var(--border-color);
    flex-shrink: 0;
  }

  .input-area textarea {
    flex: 1;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: var(--font-size);
    padding: var(--spacing-sm) var(--spacing-md);
    resize: none;
    min-height: 40px;
    max-height: 200px;
    line-height: 1.4;
  }

  .input-area textarea:focus {
    outline: none;
    border-color: var(--provider-accent);
  }

  /* The keyboard's focus is drawn, not only tinted: a border colour alone is easy to miss. */
  .input-area textarea:focus-visible {
    outline: 2px solid var(--focus-ring, var(--provider-accent));
    outline-offset: 1px;
  }

  .input-area textarea:disabled {
    opacity: 0.6;
    cursor: not-allowed;
  }

  /* Only its first line: the empty box is one line high, so a second one would be cut through. */
  .input-area textarea::placeholder {
    color: var(--fg-muted);
    max-height: 1.4em;
    overflow: hidden;
  }

  .attach-btn {
    width: 40px;
    height: 40px;
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    align-self: flex-end;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--fg-secondary);
    cursor: pointer;
  }

  .attach-btn:hover:not(:disabled) {
    color: var(--fg-primary);
    border-color: var(--provider-accent);
  }

  .attach-btn:focus-visible {
    outline: 2px solid var(--focus-ring, var(--provider-accent));
    outline-offset: 1px;
  }

  .attach-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  /* Over the whole chat, and never in the way of the drag it announces. */
  .send-btn {
    width: 40px;
    height: 40px;
    background: var(--provider-fill);
    border: none;
    border-radius: 8px;
    color: var(--provider-on-fill);
    cursor: pointer;
    display: flex;
    align-items: center;
    justify-content: center;
    font-size: 1.2em;
    transition: all 0.15s;
    flex-shrink: 0;
    align-self: flex-end;
  }

  .send-btn:hover:not(:disabled) {
    background: var(--provider-fill-hover);
  }

  .send-btn .spinner {
    border-color: color-mix(in srgb, var(--provider-on-fill) 30%, transparent);
    border-top-color: var(--provider-on-fill);
  }

  .send-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .spinner {
    width: 16px;
    height: 16px;
    border: 2px solid var(--border);
    border-top-color: var(--accent);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }
</style>
