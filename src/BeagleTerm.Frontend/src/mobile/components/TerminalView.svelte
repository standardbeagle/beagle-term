<script lang="ts">
  /**
   * One terminal, opened from the inbox (DESIGN.md "Mobile UI › Terminal view", W5): its live screen, and — where
   * the phone may type — quick answers read from the screen, a key bar, and a compose box.
   *
   * Typing is offered for an agent's terminal, and for a plain shell only when this phone has the Full terminal
   * scope. Whatever is offered, the session server decides: it refuses a secret prompt, an unsent line at the
   * computer, or a terminal another window holds (then "Type anyway" resends naming that window, which keeps the
   * terminal and shows every key). The screen itself is read-only: the phone never attaches or resizes it.
   */
  import { holdUpdates } from '../update-holds';
  import { onMount, untrack, type Snippet } from 'svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import ConsoleIcon from '$lib/components/ConsoleIcon.svelte';
  import { paneTileState } from '$lib/utils/tile-header';
  import type { ActivityState } from '$lib/utils/activity-state';
  import type { MobileTransport } from '../transport';
  import { createTerminalView, type TerminalTarget } from '../terminal-view.svelte';
  import { KEYS } from '../screen-model';
  import { ctrlChar, ctrlMenu, layoutKeyBar, loadCtrlUsage, loadKeyUsage, orderByUsage, recordCtrlUse, recordKeyUse, type BarKey } from '../key-bar';
  import WatchScreen from './WatchScreen.svelte';
  import TypingPanel from '$lib/components/TypingPanel.svelte';
  import { typingWords } from '$lib/terminal/typing-queue-words';
  import PathSheet from './PathSheet.svelte';
  import { computerOffer } from '../computer-link';
  import PhonePageLine from './PhonePageLine.svelte';
  import { phoneOffer, phonePage } from '../phone-page.svelte';
  import type { ScreenLink } from '../screen-layout';
  import { fitVisualViewport } from '../visual-viewport';
  import { quickReplies } from '../quick-replies.svelte';
  import QuickReplies from './QuickReplies.svelte';
  import HeldNotice from './HeldNotice.svelte';
  import PromptCacheNote from '$lib/components/PromptCacheNote.svelte';
  import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
  import MicButton from './MicButton.svelte';
  import RecentCommands from './RecentCommands.svelte';
  import CountMark from '$lib/components/marks/CountMark.svelte';
  import { unreadWords } from '$lib/utils/unread-messages';
  import { clock, full } from '$lib/utils/formats.svelte';
  import FilesSheet from './FilesSheet.svelte';
  import FileBrowser from './FileBrowser.svelte';
  import { createFileTransfer } from '../file-transfer.svelte';
  import { createFileBrowser } from '../file-browser.svelte';
  import { filterCommands, pickInto, unsentBehind, type AgentCommand, type PickedOver } from '../commands-model';
  import { pastedFiles } from '$lib/utils/terminal-image-paste';
  import { droppedFiles } from '$lib/utils/host-file-transfer';

  interface Props {
    transport: MobileTransport;
    target: TerminalTarget;
    name: string;
    /** It is a desktop's console: its header wears the console's icon. */
    console?: boolean;
    /** The device's scopes (`terminal` = Full terminal). */
    scopes: readonly string[];
    onclose: () => void;
    /** Messages its agent has not read, and how to show them. */
    unread?: number;
    onmessages?: () => void;
    /**
     * How it stands and since when (`knownTime`). A list card is one button, so its hover-only date is out of reach on a
     * phone: here is where the whole date is, on a tap.
     */
    when?: { said: string; at: number } | null;
    now?: number;
    /** What a message to its agent costs as it rests. */
    promptCache?: PromptCacheRecord;
    /** What stands above everything on the phone, this view included. */
    above?: Snippet;
    /**
     * The command this terminal was started for, if any; asked for once. It is typed when the shell is at its prompt, as
     * its session server sees it, and stands in the box until then.
     */
    takeLine?: () => string | null;
    /** The view closed, and that command (as it stands in the box) was not typed. Not called when it may have been. */
    onunrun?: (line: string) => void;
  }

  let { transport, target, name, console = false, scopes, onclose, unread = 0, onmessages, when = null, now = Date.now(), promptCache, takeLine, onunrun, above }: Props = $props();

  // One view per opened terminal: the parent keys this component on the process id.
  // svelte-ignore state_referenced_locally
  const view = createTerminalView(transport, target, { scopes });

  onMount(() => {
    view.start();
    return () => {
      view.stop();
      browser.stop();
      files.close();
      closed = true;
      if (!composing) handBack();
    };
  });

  $effect(() => view.setScopes(scopes));

  // Files: attach (to the terminal's computer, its path typed at the prompt as any key the phone sends), send, save.
  const files = createFileTransfer(transport, () => view.target, () => scopes, {
    type: (text, onTyped) => view.keys(text, onTyped, text.trim()),
    typingAnyway: () => anyway
  });
  let filesOpen = $state(false);
  let wholeDate = $state(false);
  /** Opens the Files sheet, optionally offering `path` to save — the hook a tapped path in the terminal uses. */
  export function openFiles(path = ''): void {
    filesPath = path;
    filesOpen = true;
  }
  let filesPath = $state('');

  // Browse the terminal's host, view a file, edit one (Transfer files; saving needs Full terminal too). One browser per
  // view, so a folder and an open file are where the user left them when the browser is opened again.
  const browser = createFileBrowser(transport, () => view.target, () => scopes);
  let browseOpen = $state(false);
  let browsePath = $state('');
  /** Opens the file browser where the terminal stands, or at `path` as the terminal printed it. */
  function openBrowser(path = ''): void {
    filesOpen = false;
    browsePath = path;
    browseOpen = true;
  }

  /** A file pasted into the compose box, or dropped on the view, is attached like one chosen in the sheet. */
  function attachFrom(list: File[], e: Event): void {
    if (!list.length) return;
    e.preventDefault();
    if (!view.canType) {
      openFiles();
      void files.upload(list);
      return;
    }
    void files.attach(list);
  }
  $effect(() => view.setAgent(target.agent));

  const ring = $derived.by((): ActivityState | null => {
    const s = view.screen?.state;
    if (view.screen?.exited) return 'disconnected';
    if (s === 'needs-input') return 'needs-input';
    if (s === 'working') return 'working';
    if (s === 'idle') return 'ready';
    return null;
  });

  // The key bar: one row that fits the width (never scrolls), Enter pinned last, the rest by use on this device; what
  // does not fit is behind ⋯. The order is read once per view so a key never moves under a finger.
  const ranked = orderByUsage(loadKeyUsage());
  // `/` is the agent's commands: a plain shell has none to list.
  const order = $derived(target.agent ? ranked : ranked.filter((k) => k !== 'slash'));
  let barWidth = $state(0);
  const bar = $derived(layoutKeyBar(barWidth, order));
  let moreOpen = $state(false);
  /**
   * Ctrl is a menu, not a modifier: the combinations people use (by use on this device), then the rest of the
   * alphabet. It opens above the key bar inside the view, so it stays within the visual viewport with the keyboard
   * up and never covers the compose box; Ctrl again, ✕ or Esc closes it, and so does sending a combination.
   */
  let ctrlOpen = $state(false);
  /**
   * The `/` sheet: the agent's slash commands, read on its host (common first, then its own), with a filter. A tap
   * puts `/name ` in front of what is in the compose box; ▶ (or a press and hold) sends it with Enter. Placed like the
   * Ctrl menu, and the two never open together.
   */
  let commandsOpen = $state(false);
  let commandFilter = $state('');
  const shownCommands = $derived(filterCommands(view.commands?.commands ?? [], commandFilter));
  let compose = $state<HTMLTextAreaElement | null>(null);
  let menu = $state(ctrlMenu(loadCtrlUsage()));

  const LABELS: Record<BarKey | 'more', string> = {
    ...Object.fromEntries(Object.entries(KEYS).map(([k, v]) => [k, v.label])),
    ctrl: 'Ctrl',
    slash: '/',
    more: '⋯'
  } as Record<BarKey | 'more', string>;
  const NAMES: Partial<Record<BarKey | 'more', string>> = {
    enter: 'Enter', esc: 'Escape', tab: 'Tab', ctrlC: 'Control C', up: 'Up', down: 'Down', left: 'Left', right: 'Right',
    pageUp: 'Page up', pageDown: 'Page down', ctrl: 'Control key combinations', slash: 'Slash commands', more: 'More keys'
  };

  function press(k: BarKey | 'more') {
    if (k === 'more') {
      moreOpen = !moreOpen;
      return;
    }
    recordKeyUse(k);
    if (k === 'ctrl') {
      if (!ctrlOpen) menu = ctrlMenu(loadCtrlUsage()); // re-ranked on open, never while it is up
      ctrlOpen = !ctrlOpen;
      commandsOpen = false;
      return;
    }
    if (k === 'slash') {
      commandsOpen = !commandsOpen;
      ctrlOpen = false;
      if (commandsOpen) {
        commandFilter = '';
        void view.loadCommands(); // refreshed on every open; the last list shows meanwhile
      }
      return;
    }
    void view.keys(KEYS[k].keys, undefined, NAMES[k] ?? LABELS[k]);
  }

  /** One tap: Ctrl+`ch` goes to the terminal and the menu closes. */
  function sendCtrl(ch: string) {
    const code = ctrlChar(ch);
    if (code === null) return;
    recordCtrlUse(ch);
    ctrlOpen = false;
    void view.keys(code, undefined, `Ctrl+${ch.toUpperCase()}`);
  }

  /** A tap: `/name ` in front of what is in the compose box, which becomes its arguments — nothing is sent. */
  function pickCommand(c: AgentCommand) {
    ({ text, over } = pickInto(text, c, view.commands?.commands ?? [], onWay, over));
    commandsOpen = false;
    compose?.focus();
  }

  /** ▶ or a press and hold: the command goes in with Enter. */
  async function runCommand(c: AgentCommand) {
    commandsOpen = false;
    await view.compose(`/${c.name}`);
  }

  function onCommandsKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      commandsOpen = false;
    }
  }

  function onCtrlMenuKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      ctrlOpen = false;
    }
  }

  /** The command waiting for the prompt. Null once it was sent, by itself or with Send: it is never sent twice by itself. */
  let toRun = $state(untrack(() => takeLine?.() ?? null));
  let text = $state(untrack(() => toRun ?? ''));
  const drawn = $derived(!!view.screen?.lines.some((l) => l.trim()));
  /** The line last sent from the box, until it is typed; and what a command picked meanwhile made of it. */
  let onWay: string | null = null;
  let over: PickedOver | null = null;
  function leaves(line: string) {
    onWay = line;
    over = null;
  }
  /** `line` was typed: it goes from the box, and what was written or picked since stays. */
  function taken(line: string) {
    text = unsentBehind(text, line, over);
    onWay = over = null;
    settled();
  }
  let closed = false;
  /** The command was not typed yet, for all this view knows: closing gives it back, and no update may reload the page. */
  let owed = untrack(() => toRun !== null);
  let releaseHold = owed ? holdUpdates() : null;
  const giveBack = untrack(() => onunrun);
  function settled() {
    owed = false;
    releaseHold?.();
    releaseHold = null;
  }
  function handBack() {
    if (owed && text.trim()) giveBack?.(text);
    settled();
  }
  $effect(() => {
    if (drawn && untrack(() => toRun !== null)) untrack(() => void runAtPrompt());
  });
  const FIRST_LOOK_MS = 250, NEXT_LOOK_MS = 1000, LOOKS = 30;
  let looking = false;
  /** The prompt was never recognised (one the user drew themselves, say): the line is theirs to send. */
  let unseen = $state<string | null>(null);
  /** Something asks before the prompt: Send would answer it. */
  let asks = $state(false);
  async function runAtPrompt() {
    if (looking) return;
    looking = true;
    let wait = FIRST_LOOK_MS;
    for (let looks = 0; looks < LOOKS; ) {
      await new Promise((r) => setTimeout(r, wait));
      wait = NEXT_LOOK_MS;
      // Changed in the box, or sent, meanwhile: then it is the user's.
      if (closed || toRun === null || text !== toRun || view.screen?.exited) break;
      if (sending || composing) continue;
      const line = toRun;
      leaves(line);
      const outcome = await onItsWay(() => view.typeAtPrompt(line, () => taken(line), settled));
      if (outcome === 'done') break;
      asks = outcome === 'asks';
      // Only a look that was made counts: offline, nothing was asked.
      if (outcome !== 'offline' && ++looks === LOOKS) unseen = line;
    }
    if (!closed) toRun = null;
  }
  async function send() {
    // Enter does not go through the Send button, so a second one must not type the same line twice.
    if (sending || composing) return;
    const sent = text;
    toRun = null;
    // Also when it goes in only after "Type anyway": until then the words stay, and what was written since is kept.
    leaves(sent);
    await onItsWay(() => view.compose(sent, () => taken(sent), settled));
  }
  /** A line of the box is on its way. Not `view.status`: a drag or an attachment meanwhile has its own word there. */
  let composing = $state(false);
  async function onItsWay<T>(request: () => Promise<T>): Promise<T> {
    composing = true;
    try {
      return await request();
    } finally {
      composing = false;
      if (closed) handBack(); // it closed meanwhile, not knowing yet
    }
  }
  let anyway: Promise<void> | null = null;
  async function typeAnyway() {
    if (composing) return;
    anyway = onItsWay(() => view.typeAnyway());
    try {
      await anyway;
    } finally {
      anyway = null;
    }
  }
  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
      e.preventDefault();
      void send();
    }
  }

  const sending = $derived(view.busy);

  // Keys that have not arrived: a line under the title, and what can be done with them behind it.
  const late = $derived(view.typing.view);
  const lateWords = $derived.by(() => {
    if (!late) return null;
    const words = typingWords(late, target.agent ?? name, view.typing.now);
    return late.why === 'refused' && view.typing.refusal ? { ...words, detail: `${view.typing.refusal} ${words.detail}` } : words;
  });
  let lateOpen = $state(false);
  const ask = $derived(late?.why ?? null);
  $effect(() => { lateOpen = !!ask; });
  /** Heard when it means something else, not every second. */
  let lateHeard = $state('');
  const lateMeaning = $derived(lateWords ? `${lateWords.title}|${lateWords.tone}` : '');
  $effect(() => { void lateMeaning; lateHeard = untrack(() => lateWords?.said ?? ''); });
  function onQueue<T>(act: () => T): T {
    const result = act();
    view.typing.changed();
    return result;
  }
  /** The refused line, for the Files sheet that covers it. */
  const refusedNow = $derived(view.status?.kind === 'refused'
    ? { text: view.status.text, words: view.status.held?.request.words, accept: view.status.held ? () => void typeAnyway() : undefined }
    : null);

  /** The link whose sheet is open: a path tapped, a link held, or (with `links`) the screen's list to choose from. */
  let path = $state<ScreenLink | null>(null);
  let links = $state<ScreenLink[] | null>(null);
  function closeLinks() {
    path = null;
    links = null;
  }
  function insert(label: string) {
    text = text && !/\s$/.test(text) ? `${text} ${label}` : `${text}${label}`;
  }
</script>

<section class="term" use:fitVisualViewport data-testid="terminal-view" data-process-id={target.processId} data-link-process={target.processId} data-link-route={target.sessionManagerId}
  aria-label="Terminal {name}"
  ondragover={(e) => { if (e.dataTransfer?.types.includes('Files')) e.preventDefault(); }}
  ondrop={(e) => attachFrom(droppedFiles(e.dataTransfer).files, e)}>
  {@render above?.()}
  <header class="head">
    <button type="button" class="back" onclick={onclose} data-testid="terminal-back" aria-label="Back to the inbox">‹</button>
    {#if console}<ConsoleIcon state={ring ? paneTileState(ring, 'shell').orb : null} size="28px" />{:else if ring}<StateRing state={ring} still announce={false} />{/if}
    <div class="title">
      <h2 class="name">{name}</h2>
      {#if when && !view.screen?.exited}
        <button type="button" class="when" aria-expanded={wholeDate} title={full(when.at)} onclick={() => (wholeDate = !wholeDate)}
          data-testid="terminal-when">{when.said} <time datetime={new Date(when.at).toISOString()}>{wholeDate ? full(when.at) : clock(when.at, now)}</time></button>
      {/if}
    </div>
    <CountMark kind="message" size="touch" count={unread} label={unreadWords(unread)} onopen={() => onmessages?.()} />
    {#if !view.screen?.exited}
      <button type="button" class="files" onclick={() => openFiles()} data-testid="terminal-files" aria-label="Files">Files</button>
    {/if}
  </header>
  <PhonePageLine />

  <span class="heard" role="status" aria-live="polite">{lateHeard}</span>
  {#if late && lateWords}
    <div class="late mobile-typing" data-tone={lateWords.tone}>
      <div class="late-line">
        <button type="button" class="late-note" aria-expanded={lateOpen} onclick={() => (lateOpen = !lateOpen)} data-testid="typing-note" data-state={late.state}
          ><span aria-hidden="true">{lateWords.mark}</span> {lateWords.said}{lateWords.age}</button>
        {#if late.thrown}
          <button type="button" class="link" data-testid="typing-undo" onclick={() => onQueue(() => view.typing.queue.bringBack())}>Undo</button>
          {#if late.state === 'idle'}
            <button type="button" class="link" data-panel-close data-testid="typing-forget" aria-label="Close" onclick={() => onQueue(() => view.typing.queue.forgetThrown())}>✕</button>
          {/if}
        {/if}
      </div>
      {#if lateOpen}
        <TypingPanel view={late} words={lateWords} onclose={() => (lateOpen = false)}
          letters={(show) => onQueue(() => view.typing.queue.ask(show))} edit={() => onQueue(() => view.typing.queue.edit())}
          drafted={(t) => onQueue(() => view.typing.queue.drafted(t))} edited={(t) => onQueue(() => view.typing.queue.edited(t))}
          send={() => onQueue(() => view.typing.queue.sendAnyway())} discard={() => onQueue(() => view.typing.queue.discard())}
          bringBack={() => onQueue(() => view.typing.queue.bringBack())} />
      {/if}
    </div>
  {/if}

  {#if view.watchError}
    <p class="banner" role="alert" data-testid="terminal-watch-error">{view.watchError}</p>
  {/if}

  {#if view.screen}
    <WatchScreen screen={view.screen} onscroll={view.canType && !view.screen.exited ? (b) => void view.scroll(b) : undefined} onpath={(link) => { links = null; path = link; }}
      onlinks={(all, link) => { links = link ? null : all; path = link ?? null; }} />
  {:else if !view.watchError}
    <p class="muted center">Loading the screen…</p>
  {/if}

  {#if view.screen?.exited}
    <p class="muted" data-testid="terminal-ended">This terminal has ended.</p>
    {#if text.trim()}
      <p class="muted">Not sent:</p>
      <blockquote class="unsent" data-testid="terminal-unsent">{text}</blockquote>
    {/if}
  {:else if view.screen?.state === 'suspended'}
    <!-- Nothing typed reaches a stopped program, so the keys give way to the one act that helps. -->
    <div class="status" data-kind="refused" role="status" data-testid="terminal-suspended">
      <span>{view.status?.kind === 'refused' && view.status.whileStopped ? view.status.text : 'Paused by Ctrl+Z.'}</span>
      <button type="button" class="answer" disabled={sending} onclick={() => void view.resume()} data-testid="terminal-resume">Resume</button>
    </div>
  {:else if view.canType}
    {#if view.answers.length}
      <div class="answers" role="group" aria-label="Quick answers" data-testid="terminal-answers">
        {#each view.answers as a (a.keys)}
          <button type="button" class="answer" disabled={sending} onclick={() => void view.answer(a)}
            data-testid="terminal-answer" data-keys={a.keys}>{a.label}</button>
        {/each}
      </div>
    {/if}

    {#if view.status && view.status.kind !== 'sending'}
      <div class="status" data-kind={view.status.kind} role="status" data-testid="terminal-status">
        <HeldNotice text={view.status.text} words={view.status.held?.request.words} busy={composing} onaccept={view.status.held ? () => void typeAnyway() : undefined} />
        <button type="button" class="link" onclick={() => view.dismissStatus()} aria-label="Dismiss">✕</button>
      </div>
    {/if}

    {#if commandsOpen}
      <!-- svelte-ignore a11y_no_noninteractive_element_interactions (Esc closes it; every item is a button) -->
      <div class="ctrl-menu commands" role="dialog" aria-label="Slash commands" data-testid="terminal-commands" tabindex="-1"
        onkeydown={onCommandsKey}>
        <div class="ctrl-head">
          <input class="filter" type="search" bind:value={commandFilter} placeholder="Filter commands" aria-label="Filter commands"
            autocomplete="off" autocapitalize="off" spellcheck="false" enterkeyhint="search" data-testid="terminal-commands-filter" />
          <button data-panel-close type="button" class="link" onclick={() => (commandsOpen = false)} aria-label="Close" data-testid="terminal-commands-close">✕</button>
        </div>
        {#if view.commandsError}
          <p class="muted" role="status" data-testid="terminal-commands-error">{view.commandsError}</p>
        {:else if !view.commands && view.commandsLoading}
          <p class="muted" data-testid="terminal-commands-loading">Reading the commands…</p>
        {:else if view.commands && !view.commands.commands.length}
          <p class="muted">No slash commands for this terminal.</p>
        {:else if view.commands && !shownCommands.length}
          <p class="muted">Nothing matches “{commandFilter}”.</p>
        {/if}
        <ul class="command-list" aria-label="Commands">
          {#each shownCommands as c (c.name)}
            <li class="command" data-source={c.source}>
              <button type="button" class="command-pick" onclick={() => pickCommand(c)}
                oncontextmenu={(e) => { e.preventDefault(); void runCommand(c); }}
                data-testid="terminal-command" data-name={c.name} aria-label="/{c.name}{c.description ? `: ${c.description}` : ''}">
                <b>/{c.name}</b>{#if c.description}<span>{c.description}</span>{/if}
              </button>
              <button type="button" class="command-run" disabled={sending} onclick={() => void runCommand(c)}
                data-testid="terminal-command-run" aria-label="Run /{c.name}">▶</button>
            </li>
          {/each}
        </ul>
        {#if view.commands?.truncated}<p class="muted">Not every command file was read.</p>{/if}
      </div>
    {/if}
    {#if ctrlOpen}
      <!-- svelte-ignore a11y_no_noninteractive_element_interactions (Esc closes it; every item is a button) -->
      <div class="ctrl-menu" role="dialog" aria-label="Control keys" data-testid="terminal-ctrl-menu" tabindex="-1"
        onkeydown={onCtrlMenuKey}>
        <div class="ctrl-head">
          <span>Ctrl +</span>
          <button data-panel-close type="button" class="link" onclick={() => (ctrlOpen = false)} aria-label="Close" data-testid="terminal-ctrl-close">✕</button>
        </div>
        <div class="ctrl-common" role="group" aria-label="Common">
          {#each menu.common as c (c.ch)}
            <button type="button" class="ctrl-item" disabled={sending} onclick={() => sendCtrl(c.ch)}
              data-testid="terminal-ctrl" data-ch={c.ch} aria-label="Control {c.ch}: {c.hint}">
              <b>^{c.ch}</b><span>{c.hint}</span>
            </button>
          {/each}
        </div>
        <div class="ctrl-rest" role="group" aria-label="Other letters">
          {#each menu.rest as c (c.ch)}
            <button type="button" class="ctrl-key" disabled={sending} onclick={() => sendCtrl(c.ch)}
              data-testid="terminal-ctrl" data-ch={c.ch} aria-label="Control {c.ch}">^{c.ch}</button>
          {/each}
        </div>
      </div>
    {/if}
    {#if moreOpen && bar.overflow.length}
      <div class="keys more-row" role="toolbar" aria-label="More keys" data-testid="terminal-keys-more">
        {#each bar.overflow as k (k)}
          <button type="button" class="key" disabled={sending && k !== 'ctrl'} onclick={() => press(k)}
            data-testid="terminal-key" data-key={k} aria-label={NAMES[k]}
            aria-expanded={k === 'ctrl' ? ctrlOpen : k === 'slash' ? commandsOpen : undefined}>{LABELS[k]}</button>
        {/each}
      </div>
    {/if}
    <div class="keys" role="toolbar" aria-label="Keys" data-testid="terminal-keys" bind:clientWidth={barWidth}>
      {#each bar.row as k (k)}
        <button type="button" class="key" class:enter={k === 'enter'} disabled={sending && k !== 'more' && k !== 'ctrl'}
          onclick={() => press(k)} data-testid={k === 'more' ? 'terminal-keys-toggle' : 'terminal-key'} data-key={k}
          aria-label={NAMES[k]} aria-expanded={k === 'more' ? moreOpen : k === 'ctrl' ? ctrlOpen : k === 'slash' ? commandsOpen : undefined}>{LABELS[k]}</button>
      {/each}
    </div>

    {#if target.agent && !view.answers.length}
      <QuickReplies replies={quickReplies.list} disabled={sending} onreply={(t) => void view.compose(t)} />
    {/if}

    {#if toRun !== null}
      <p class="muted" role="status" data-testid="terminal-waiting">
        {asks ? 'It is asking something first. Your command runs after that, at the prompt.' : 'Runs when the shell shows its prompt. Send runs it now.'}
      </p>
    {:else if unseen !== null && unseen === text}
      <p class="muted" role="status" data-testid="terminal-unseen">Not run: the shell’s prompt was not recognised. Look at the screen, then tap Send.</p>
    {/if}
    {#if !target.agent && !text}
      <RecentCommands limit={3} disabled={sending} onpick={(c) => { text = c; compose?.focus(); }} />
    {/if}

    <PromptCacheNote record={promptCache?.working ? undefined : promptCache} {now} />
    <form class="compose" onsubmit={(e) => { e.preventDefault(); void send(); }}>
      <textarea bind:this={compose} bind:value={text} rows="1" maxlength="4096" placeholder={target.agent ? 'Message the agent' : 'Type a command'}
        autocapitalize={target.agent ? 'sentences' : 'off'} {...{ autocorrect: target.agent ? 'on' : 'off' }} spellcheck={!!target.agent}
        enterkeyhint="send" onkeydown={onKeydown} onpaste={(e) => attachFrom(pastedFiles(e.clipboardData), e)}
        data-testid="terminal-compose" aria-label="Compose"></textarea>
      <MicButton value={text} onvalue={(v) => (text = v)} disabled={sending || composing} />
      <button type="submit" class="send" disabled={sending || composing || !text.trim()} data-testid="terminal-send">Send</button>
    </form>
  {:else}
    <p class="muted readonly" data-testid="terminal-readonly">
      Read-only. This is a plain shell; to type into shells from this phone, turn on “Full terminal” for it in
      BeagleTerm › Settings › Remote access on your computer.
    </p>
  {/if}
  {#if path || links}
    <PathSheet link={path} links={links ?? []} oninsert={view.canType && !view.screen?.exited ? insert : undefined}
      ondownload={(p) => { closeLinks(); openFiles(p); }} onview={files.allowed ? (p) => { closeLinks(); openBrowser(p); } : undefined}
      {...computerOffer(transport, view.target, scopes)} {...phoneOffer(phonePage, view.target)} onclose={closeLinks} />
  {/if}

  {#if files.status && !filesOpen}
    <div class="status" data-kind={files.status.kind === 'error' ? 'refused' : 'sent'} role="status" data-testid="terminal-files-status">
      <span>{files.status.text}{#each files.status.paths ?? [] as p (p)}{' '}<code class="path">{p}</code>{/each}</span>
      {#if files.status.cancel}
        <button type="button" class="link" onclick={files.status.cancel} data-testid="terminal-files-cancel">Cancel</button>
      {:else}
        {#if files.status.retry}
          <button type="button" class="link" onclick={files.status.retry} data-testid="terminal-files-retry">Retry</button>
        {/if}
        {#if files.status.typePaths && view.canType}
          <button type="button" class="link" disabled={sending || composing} onclick={files.status.typePaths} data-testid="terminal-files-type">Type {(files.status.paths?.length ?? 0) > 1 ? 'their paths' : 'its path'}</button>
        {/if}
        {#if files.status.kind !== 'busy'}
          <button type="button" class="link" onclick={() => files.dismiss()} aria-label="Dismiss">✕</button>
        {/if}
      {/if}
    </div>
  {/if}
</section>

{#if filesOpen}
  <FilesSheet {files} refused={refusedNow} typing={sending || composing} canType={view.canType} initialPath={filesPath} onclose={() => (filesOpen = false)} onbrowse={() => openBrowser()} />
{/if}

{#if browseOpen}
  <FileBrowser {browser} initialPath={browsePath} onclose={() => (browseOpen = false)}
    onsave={(p) => { browseOpen = false; openFiles(p); }} />
{/if}

<style>
  .term {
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

  .heard { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
  .late { flex: none; display: flex; flex-direction: column; gap: 6px; font-size: 14px; }
  .late-line { display: flex; align-items: center; gap: 8px; }
  .late-note {
    flex: 1;
    min-width: 0;
    min-height: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border-strong);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    text-align: start;
    font-variant-numeric: tabular-nums;
  }
  .late[data-tone='ask'] .late-note { border-color: var(--state-needs); font-weight: 600; }
  .late > :global(.typing-panel) { font-size: 14px; }

  .back {
    min-width: 44px;
    min-height: 44px;
    border: none;
    background: transparent;
    color: var(--accent);
    font-size: 28px;
    line-height: 1;
  }

  .files {
    /* The touch minimum for buttons (--tap in global.css) would let a long title squeeze the word out of its padding. */
    flex: none;
    margin-left: auto;
    min-height: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }

  .title {
    min-width: 0;
  }

  .when {
    position: relative;
    display: block;
    padding: 0;
    border: none;
    background: none;
    text-align: start;
    font: inherit;
    font-size: 12px;
    line-height: 1.4;
    color: var(--text-muted);
  }

  /* A finger's target, without taking room: the name above it is no button. */
  .when::after {
    content: '';
    position: absolute;
    inset: -22px -8px -6px;
  }

  .name {
    font-size: 17px;
    font-weight: 650;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .term > :global(.watch) {
    flex: 1;
  }

  .answers {
    display: flex;
    gap: 6px;
    overflow-x: auto;
    flex: none;
    -webkit-overflow-scrolling: touch;
  }

  /* One row that fits (key-bar.ts sizes it from this width): every key shares the width, none under 44px, no
     sideways scroll. The gap is key-bar.ts's KEY_GAP_PX. */
  .keys {
    display: flex;
    gap: 6px;
    flex: none;
    overflow: hidden;
  }

  .keys .key {
    flex: 1 1 0;
    padding: 0 4px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: clip;
  }

  .keys .key.enter {
    flex-grow: 1.6;
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
  }

  .keys .key[aria-pressed='true'],
  .keys .key[aria-expanded='true'] {
    border-color: var(--accent);
    color: var(--accent);
  }

  .more-row {
    flex-wrap: wrap;
  }

  /* The Ctrl menu: inside the view (which fits the visual viewport), above the key bar, scrolling within itself so
     the screen, the bar and the compose box stay on screen with the keyboard up. */
  .ctrl-menu {
    flex: none;
    max-height: 42%;
    overflow-y: auto;
    overscroll-behavior: contain;
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 6px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
  }

  .ctrl-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    font-size: 13px;
    color: var(--text-muted);
    padding-left: 4px;
  }

  .ctrl-head .link {
    min-width: 44px;
    min-height: 44px;
  }

  .filter {
    flex: 1;
    min-height: 44px;
    padding: 0 10px;
    margin-right: 6px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    font-size: 16px;
  }

  .command-list {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }

  .command {
    display: flex;
    gap: 6px;
  }

  .command-pick {
    flex: 1;
    min-width: 0;
    min-height: 44px;
    display: flex;
    flex-direction: column;
    justify-content: center;
    align-items: flex-start;
    padding: 4px 10px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    text-align: left;
  }

  .command-pick b {
    font-family: var(--font-mono, ui-monospace, monospace);
    font-weight: 600;
  }

  .command-pick span {
    font-size: 13px;
    color: var(--text-muted);
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .command-run {
    min-width: 44px;
    min-height: 44px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--accent);
    font: inherit;
  }

  .ctrl-common {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(150px, 1fr));
    gap: 6px;
  }

  .ctrl-rest {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(44px, 1fr));
    gap: 6px;
  }

  .ctrl-item,
  .ctrl-key {
    min-height: 44px;
    min-width: 44px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    font-size: 15px;
  }

  .ctrl-item {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 0 10px;
    text-align: left;
  }

  .ctrl-item b {
    font-family: var(--font-mono, ui-monospace, monospace);
    min-width: 2.2ch;
  }

  .ctrl-item span {
    font-size: 13px;
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .more-row .key {
    flex: 1 0 calc((100% - 18px) / 4);
  }

  .answers {
    flex-wrap: wrap;
  }

  .answer,
  .key,
  .send {
    min-height: 44px;
    min-width: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 15px;
    flex: none;
  }

  .answer {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .compose {
    display: flex;
    gap: 6px;
    flex: none;
  }

  .compose textarea {
    flex: 1;
    min-height: 44px;
    max-height: 120px;
    padding: 10px;
    border-radius: 10px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: 16px;
    resize: none;
  }

  .send {
    background: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 600;
  }

  button:disabled {
    opacity: 0.5;
  }

  .status {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 8px 10px;
    border-radius: 10px;
    font-size: 14px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
  }

  .status span {
    flex: 1;
  }

  .status[data-kind='refused'],
  .status[data-kind='not-submitted'] {
    background: var(--intent-warning-bg);
    border-color: color-mix(in srgb, var(--intent-warning) 40%, transparent);
  }

  .link {
    min-height: 32px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
  }

  .banner {
    padding: 10px 12px;
    border-radius: 10px;
    background: var(--intent-warning-bg);
    font-size: 14px;
  }

  .muted {
    color: var(--text-muted);
    font-size: 14px;
  }

  .center {
    text-align: center;
    margin-top: 20vh;
  }

  .readonly {
    padding: 10px 4px;
  }

  .unsent {
    margin: 0 12px 12px;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    user-select: text;
  }
</style>
