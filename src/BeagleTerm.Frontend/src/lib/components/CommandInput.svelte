<script lang="ts">
  import { onMount, flushSync, untrack } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { consoleStore } from '$lib/stores/console.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { EnhanceKey } from '$lib/stores/execution-actions.svelte';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { queryBashModeStatus } from '$lib/utils/bash-mode-status';
  import { helpMode } from '$lib/utils/command-help';
  import { parseOneShot } from '$lib/utils/console-target';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { stopControlLabel, type StopControl } from '$lib/utils/execution-stop';
  import { getPlaceholder, LINK_DOWN_PLACEHOLDER, withConnectElapsed, withoutHint } from '$lib/utils/placeholder';
  import { tabArrival, type TabArrival } from '$lib/utils/tab-arrival';
  import { isTerminalFocused, TERMINAL_ESCAPE_CHORD } from '$lib/utils/terminal-focus';
  import CommandHelpPopup from './CommandHelpPopup.svelte';
  import ConsoleTarget from './ConsoleTarget.svelte';
  import { createBarLayout } from './command-input/bar-layout.svelte';
  import CompletionList from './command-input/CompletionList.svelte';
  import { createCompletions } from './command-input/completions.svelte';
  import { createEnhancedPreviews } from './command-input/enhanced-preview.svelte';
  import { createEntry } from './command-input/entry.svelte';
  import { createEntryKeys } from './command-input/entry-keys';
  import { createCommandHelp } from './command-input/help.svelte';
  import { createLastCommand } from './command-input/last-command.svelte';
  import LastCommandLines from './command-input/LastCommandLines.svelte';
  import PromptPlace from './command-input/PromptPlace.svelte';
  import { createPromptTarget } from './command-input/prompt-target.svelte';
  import { createRecall } from './command-input/recall.svelte';
  import { createSubmit, type Submit } from './command-input/submit.svelte';

  interface Props {
    /**
     * The desktop this input belongs to (one is mounted per desktop). Session-scoped answers it
     * asks for — the PsBash status — are asked for and applied to THIS desktop's session only.
     */
    desktopId?: string;
    /**
     * The tab is running commands (after the busy debounce): the queue's controls, which have no other home, sit at
     * the bar's end — never as a row between the output and the bar. The bar's own text already says what runs.
     */
    busy?: { control: StopControl | null; onBackground: () => void; onStopQueue: () => void } | null;
    /** Tab with nothing typed: where the keyboard goes instead (the start page). False: to the next control, as anywhere. */
    onEmptyTab?: () => boolean;
  }

  let { desktopId, busy = null, onEmptyTab }: Props = $props();
  const tab: TabArrival = { arrived: false };

  // Key combo that focuses the command input (shown as a hint when unfocused). While a terminal has
  // the keyboard that combo is the program's input (Ctrl+/ is readline's undo), so the hint names
  // the eject chord instead: the one key a focused terminal gives back (terminal-focus.ts).
  const focusCombo = keybindingsStore.getKeysForAction('command:focus');
  let terminalHasKeyboard = $state(false);
  const hintCombo = $derived(terminalHasKeyboard ? TERMINAL_ESCAPE_CHORD : focusCombo);

  // What the bar is made of, each part beside what changes with it (./command-input). Made in this order: their effects run in it.
  const prompt = createPromptTarget({ get desktopId() { return desktopId; } });
  const entry = createEntry();
  const last = createLastCommand(prompt, entry);
  const recall = createRecall(prompt, entry, (line) => { void submit.handleExecute(line); });
  const preview = createEnhancedPreviews(prompt, entry);
  const submit: Submit = createSubmit(prompt, recall, preview, { clearCompletions: () => list.clearCompletions() });
  const list = createCompletions(prompt, entry);

  /** The entry names the key that brings the keyboard to it. */
  const focusHintShown = $derived(!busy && !entry.inputFocused && !!hintCombo && desktopStore.isSessionReady && !submit.linkNoteShown);

  // Blur hides the dropdown after a grace period (so a click on an item lands first). The timer
  // must die when focus comes back: left running, a blur-then-refocus followed by Tab within the
  // grace period opened the dropdown only for the old blur to close it — phantom text, no list.
  let blurTimer: ReturnType<typeof setTimeout> | null = null;

  // PsBash runtime module status — queried per session
  let psBashLoaded = $state(true);
  let psBashError = $state<string | null>(null);

  // Clear completions and cancel debounce when desktop becomes hidden.
  // Unsubscribed on destroy so a remount never stacks a second registration.
  const desktopLifecycle = getDesktopLifecycle();
  $effect(() => desktopLifecycle?.onHide(() => {
    list.cancelDebounce();
    list.clearCompletions();
    help.clearCommandHelp();
  }) ?? undefined);

  const help = createCommandHelp(prompt, entry, list);

  // The focuses nobody asked for — a command finished, the session came up — are OFFERS to the one
  // focus owner (center-focus.svelte.ts): they land only when focus is nowhere, so they never take
  // the keyboard from a field, the rail or another pane's terminal. And they are THIS desktop's:
  // `isExecuting` / `isSessionReady` describe the active desktop's foreground, so a desktop switch
  // or a foreground change flips them without anything having finished — every desktop's input
  // used to read that as "command done" and grab the keyboard (out of the rail, mid-switch).
  // An interactive program's own exit hands the keyboard back itself (InlinePtyTerminal).
  let wasExecuting = false;
  let edgeKey: string | null = null;
  let wasSessionReady = false;
  $effect(() => {
    const isExecuting = desktopStore.isExecuting;
    const ready = desktopStore.isSessionReady;
    const active = desktopStore.activeDesktopId;
    const key = `${active}\u0000${desktopStore.activeDesktop?.foregroundProcessId ?? ''}`;
    const mine = !desktopId || desktopId === active;
    const sameFront = key === edgeKey;
    edgeKey = key;
    const finished = sameFront && wasExecuting && !isExecuting;
    const cameUp = sameFront && !wasSessionReady && ready;
    wasExecuting = isExecuting;
    wasSessionReady = ready;
    if (mine && finished) untrack(() => centerFocus.offer(active));
    else if (mine && cameUp) untrack(() => centerFocus.offer(active, { unlessTyping: true }));
  });

  /**
   * PsBash status for THIS input's session: its own desktop's foreground session (the active one
   * when no desktop was given). Asked once per session it lands on, by a correlated request that
   * only ever answers that question — see lib/utils/bash-mode-status. A reply for a session this
   * input has since left is dropped; "cannot tell" (null) clears the warning rather than raising
   * it.
   */
  const statusSessionId = $derived.by(() => {
    if (!desktopId) return desktopStore.activeSessionId;
    const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
    return desktop?.processes.find((p) => p.id === desktop.foregroundProcessId)?.sessionId ?? null;
  });

  $effect(() => {
    const sessionId = statusSessionId;
    if (!sessionId) return;
    const lifetime = new AbortController();
    void queryBashModeStatus(sessionId, lifetime.signal).then((status) => {
      if (lifetime.signal.aborted) return;
      psBashLoaded = status?.loaded ?? true;
      psBashError = status?.error ?? null;
      // A reply callback, outside any Svelte event: paint now (flush-sync rule).
      flushSync();
    });
    return () => lifetime.abort();
  });

  onMount(() => {
    // No focus of its own on mount: the desktop's center offers itself once it is on screen and
    // focus is nowhere (serveCenterFocus) — one target at startup, not one per desktop's input.

    // focusin/focusout bubble, so the document sees focus enter and leave every terminal. A
    // focusout runs before the next element has focus; read activeElement once it has.
    const trackTerminalFocus = () => { terminalHasKeyboard = isTerminalFocused(); };
    const trackTerminalBlur = () => { queueMicrotask(trackTerminalFocus); };
    document.addEventListener('focusin', trackTerminalFocus);
    document.addEventListener('focusout', trackTerminalBlur);

    return () => {
      document.removeEventListener('focusin', trackTerminalFocus);
      document.removeEventListener('focusout', trackTerminalBlur);
      list.dispose();
      if (blurTimer) clearTimeout(blurTimer);
      help.dispose();
    };
  });

  // The ghost belongs at the end of the input, so it has to follow the caret. The arrow keys,
  // Home and End clear the completion outright (handleKeyDown); a click that puts the caret
  // mid-line did not, and left the ghost hanging after text the caret was no longer at.
  function syncPhantomToCaret() {
    if (list.completionResult) list.updatePhantomText();
    help.scheduleCommandHelp();
  }

  // A caret moved by a key changes which argument it is on, so the popup follows it.
  function handleKeyUp(event: KeyboardEvent) {
    if (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === 'Home' || event.key === 'End') {
      help.scheduleCommandHelp();
    }
  }

  const layout = createBarLayout(entry, list);
  const handleKeyDown = createEntryKeys(prompt, entry, last, recall, submit, list, help, { tab, onEmptyTab: () => onEmptyTab?.() });

  function handleInput(event: Event) {
    const target = event.target as HTMLTextAreaElement;
    const value = target.value;
    if (submit.keptForNewProgram(target, value)) return;
    desktopStore.setInput(value);
    recall.historyKeys.noteInput(value);
    entry.syncOverlayScroll();

    // The list on screen no longer matches the input: make it inert at once, but leave it painted
    // until the reply for the new input lands (see ghostCompletions).
    if (!value.trim()) {
      list.clearCompletions();
    } else {
      const shown = list.showDropdown && list.completions.length > 1 ? list.completions : null;
      list.clearCompletions();
      if (shown) list.ghostCompletions = shown;
    }
    list.completionsAnswered = false;

    if (value.trim()) help.scheduleCommandHelp(); else help.clearCommandHelp();

    list.scheduleCompletions();
  }

  function handleCompletionClick(index: number) {
    list.applyCompletion(index);
    entry.inputElement?.focus();
  }

  let targetRef = $state<{ openDialog: () => void; retargetNumber: (n: number) => Promise<boolean> } | undefined>(undefined);
  let announcement = $state('');

  // The CLI's settings exist on its daemon from first sight.
  $effect(() => {
    const c = prompt.cli;
    if (!c || !prompt.isCli) return;
    untrack(() => void consoleStore.ensure(c));
  });

  // Ctrl+Alt+H / Ctrl+Alt+1…9 reach the active desktop's entry from anywhere (App.svelte → consoleUi).
  $effect(() => {
    if (!prompt.isCli || desktopStore.activeDesktopId !== desktopId) return;
    return consoleUi.register({
      openTarget: () => targetRef?.openDialog(),
      retarget: async (n: number) => {
        const had = parseOneShot(desktopStore.inputBuffer);
        const ok = (await targetRef?.retargetNumber(n)) ?? false;
        // An explicit switch beats a one-shot: the typed token goes, and the choice is sticky.
        if (ok && had.kind === 'token') desktopStore.setInput(had.rest);
        return ok;
      }
    });
  });

  function onTargetApplied(text: string) {
    const had = parseOneShot(desktopStore.inputBuffer);
    if (had.kind === 'token') {
      desktopStore.setInput(had.rest);
      announcement = `@${had.name} removed; ${text.charAt(0).toLowerCase()}${text.slice(1)}`;
    } else {
      announcement = text;
    }
    entry.inputElement?.focus();
  }

  // Expose focus method for external callers
  export function focus() {
    entry.inputElement?.focus();
  }

  /** Runs `line` as if typed and submitted here: a block's Rerun goes the same way as Enter (`enhance`: handleExecute). */
  export function runLine(line: string, enhance: EnhanceKey | null) {
    if (!line.trim() || submit.holdWhileLinkDown(line)) return;
    entry.inputElement?.focus();
    // A line being typed is not the user's to lose to a Rerun, nor the rerun's program's to get.
    void submit.handleExecute(line, enhance, desktopStore.inputBuffer ? submit.submitTarget(true) : null);
  }

  /**
   * The failed restore connect for the tab in front, if there is one. Scoped to the foreground
   * process: another tab's failure is another tab's Retry.
   */
  const connectFailure = $derived(
    restoreStatus.connectFailure(desktopStore.activeForegroundProcess?.id ?? '')
  );

  // How long the foreground session has been connecting: the placeholder says "Connecting to build… 4s". One timer, only
  // while connecting and only while the window can be seen.
  const connecting = $derived(!desktopStore.isSessionReady && !!desktopStore.connectionStatus);
  let connectingSince = $state<number | null>(null);
  let connectingNow = $state(0);
  $effect(() => {
    if (!connecting) {
      connectingSince = null;
      return;
    }
    const since = untrack(() => connectingSince) ?? Date.now();
    connectingSince = since;
    connectingNow = Date.now();
    return whileVisible(() => { connectingNow = Date.now(); }, 1000);
  });
  const connectElapsedMs = $derived(connecting && connectingSince !== null ? Math.max(0, connectingNow - connectingSince) : null);
  const placeholder = $derived(connecting
    ? withConnectElapsed(desktopStore.connectionStatus ?? '', connectElapsedMs)
    : getPlaceholder(desktopStore.isSessionReady, desktopStore.connectionStatus, desktopStore.activeExecutionIds.length, desktopStore.foregroundKind, submit.linkDown,
      desktopStore.commandHoldingShell(prompt.promptSmId)));
  /** In a narrow bar only the first of its words fit: "Running...", not "Running... (ty…". A lost link is said whole above it. */
  const drawnPlaceholder = $derived(placeholder === LINK_DOWN_PLACEHOLDER ? 'Reconnecting...' : layout.stackedTwice ? withoutHint(placeholder) : placeholder);

  const alternateKey = keybindingsStore.getKeysForAction('command:alternate');
</script>

<!-- A host that needs setup shows its card in the output area (Terminal.svelte); the bar is tinted meanwhile. -->
<div class="command-input" class:at-top={settingsStore.inputPosition === 'top'} class:command-failed={!!last.lastFailure} class:connect-failed={!!connectFailure} class:busy={!!busy} class:launch-asking={!!last.launchConfirm} class:searching={!!recall.searchView} class:stacked={layout.stacked} class:stacked-twice={layout.stackedTwice} bind:this={entry.rootElement} data-ready={desktopStore.activeSessionId ? '' : undefined} data-command-failed={last.lastFailure ? last.lastFailure.kind : undefined}>
  <LastCommandLines {last} onCleared={() => { if (!inputMode.touch) entry.inputElement?.focus(); }} />
  {#if submit.linkNoteShown}
    <!-- In the bar itself: nothing goes between the output and the command bar. -->
    <div class="link-line">
      <span class="link-note" role="status" data-testid="link-note">{!submit.linkDown
        ? 'BeagleTerm is back. This has not run.'
        : submit.heldShown ? 'Not run. Kept here while BeagleTerm reconnects.' : 'Reconnecting. Commands will not run yet.'}</span>
      {#if !submit.linkDown}
        <button type="button" class="connect-retry" data-testid="link-run-again" onmousedown={(e) => e.preventDefault()}
          onclick={() => { const line = submit.heldLine; if (line) void submit.handleExecute(line); }}>Run</button>
      {/if}
    </div>
  {/if}
  <div class="bar-context">
  {#if prompt.isCli}
    <ConsoleTarget
      bind:this={targetRef}
      cli={prompt.cli}
      oneShot={prompt.oneShot}
      unknownOneShot={prompt.unknownOneShot}
      {psBashLoaded}
      {psBashError}
      entryAtTop={settingsStore.inputPosition === 'top'}
      leaveOut={layout.buttonLeavesOut}
      onApplied={onTargetApplied}
      onConnectOther={() => consoleUi.connectOther()}
      onClosed={() => entry.inputElement?.focus()}
    />
  {/if}
  <PromptPlace {prompt} />
  </div>
  <span class="sr-only" aria-live="polite" data-testid="console-announce">{announcement}</span>
  {#if submit.entryQuestion}
    <div class="entry-question" role="alert" data-testid="console-entry-question">
      <span>{submit.entryQuestion.text}</span>
      {#each submit.entryQuestion.actions as a (a.label)}
        <button type="button" onclick={a.run}>{a.label}</button>
      {/each}
    </div>
  {/if}
  <div class="bar-entry">
  {#if !prompt.targetWithoutShell && !desktopStore.isSessionReady && desktopStore.connectionStatus}
    <span class="prompt connecting-prompt" title={desktopStore.connectionStatus}>
      <span class="connecting-spinner" aria-hidden="true"></span>
    </span>
  {:else}
    <span class="prompt" aria-hidden="true">❯</span>
  {/if}
  {#if recall.searchView}
    <!-- bash's (reverse-i-search)`query': the match itself is on the line. -->
    <span class="reverse-search" class:failed={recall.searchView.failed} data-testid="reverse-search" role="status" aria-live="polite" title={recall.searchView.query}>
      {#if layout.stacked}{recall.searchView.failed ? 'no match' : 'search'}{:else}{recall.searchView.failed ? '(failed reverse-i-search)' : '(reverse-i-search)'}{/if}`<span class="rs-query" data-testid="reverse-search-query">{recall.searchView.query}</span>':
    </span>
  {/if}
  <div
    class="input-wrapper"
    title={focusHintShown ? `${terminalHasKeyboard ? 'The terminal has the keyboard. Release it to the command input' : 'Focus command input'} (${hintCombo})` : undefined}
  >
    <div class="input-overlay" aria-hidden="true" bind:this={entry.overlayElement}>
      <span class="input-mirror">{desktopStore.inputBuffer}</span>{#if prompt.machineGhost}<span class="phantom-text" data-testid="machine-ghost">{prompt.machineGhost}</span>{:else if list.phantomText}<span class="phantom-text">{list.phantomText}</span>{/if}
    </div>
    {#if desktopStore.isSessionReady && !desktopStore.inputBuffer}
      <span class="entry-placeholder" aria-hidden="true" data-testid="entry-placeholder">{drawnPlaceholder}</span>
    {/if}
    <textarea
      bind:this={entry.inputElement}
      class="input"
      rows="1"
      value={desktopStore.inputBuffer}
      use:tabArrival={tab}
      oninput={handleInput}
      onpaste={(e) => {
        const text = e.clipboardData?.getData('text/plain') ?? '';
        if (text && recall.historyKeys.pasteIntoSearch(text)) e.preventDefault();
      }}
      onscroll={entry.syncOverlayScroll}
      onkeydown={handleKeyDown}
      onmouseup={syncPhantomToCaret}
      onkeyup={handleKeyUp}
      onfocus={() => {
        entry.inputFocused = true;
        if (blurTimer) { clearTimeout(blurTimer); blurTimer = null; }
      }}
      onblur={() => {
        entry.inputFocused = false;
        if (blurTimer) clearTimeout(blurTimer);
        blurTimer = setTimeout(() => {
          blurTimer = null;
          if (!entry.inputFocused) list.showDropdown = false;
        }, 150);
      }}
      disabled={!desktopStore.isSessionReady}
      {placeholder}
      spellcheck="false"
      autocomplete="off"
      autocapitalize="off"
      class:connecting
    ></textarea>

    <!-- The hints stay in the entry's own box, so they never lie over the bar's other controls. -->
    {#if focusHintShown}
      <!-- Names the keys only. A click goes to the input beneath, which takes the focus; the wrapper has the tooltip. -->
      <span class="focus-hint way-to-entry" class:beside-line={desktopStore.inputBuffer !== ''} data-testid="focus-hint">
        <kbd>{hintCombo}</kbd>
        <span class="focus-hint-label">{terminalHasKeyboard ? 'to leave the terminal' : 'to focus'}</span>
      </span>
    {/if}
    {#if !busy && entry.inputFocused && !desktopStore.inputBuffer && desktopStore.isSessionReady && !submit.linkNoteShown}
      <!-- Idle hint: what the keyboard can do from an empty prompt. Gone as soon as you type, or the focus leaves the
           input: Tab passes it, or it would vanish with the focus on it. F1 does the same. -->
      <button type="button" class="focus-hint idle-hint" tabindex="-1" data-no-tab title="Open the keyboard help (F1)"
        onclick={() => window.dispatchEvent(new CustomEvent('beagle:open-help'))}>
        <kbd>Alt+↑</kbd><span class="focus-hint-label">history</span>
        <kbd>F1</kbd><span class="focus-hint-label">help</span>
      </button>
    {/if}
    {#if preview.enhancedHint && !submit.linkNoteShown}
      <!-- What this line opens, and the key for the other. Never in the way: a click goes to the input beneath. -->
      <div class="focus-hint enhanced-hint" data-testid="enhanced-hint" role="status">
        <kbd>Enter</kbd><span class="focus-hint-label">{preview.enhancedHint.enter}</span>
        {#if preview.enhancedHint.other}<kbd class="other">{alternateKey}</kbd><span class="focus-hint-label other">{preview.enhancedHint.other}</span>{/if}
      </div>
    {:else if help.hints.length > 0 && !submit.linkNoteShown}
      <!-- Parameter hints: the ones still needed first. A click adds it to the line. -->
      <div class="focus-hint param-hints" data-testid="parameter-hints">
        {#each help.hints as h (h.name)}
          <button type="button" class="param-hint" class:needed={h.mandatory} onmousedown={(e) => e.preventDefault()}
            onclick={() => help.addParameter(h.name)} title={h.mandatory ? `Needed: -${h.name} <${h.type}>` : `-${h.name} <${h.type}>`}>
            -{h.name}{#if !h.isSwitch}<span class="param-type">{' '}{h.type}</span>{/if}
          </button>
        {/each}
      </div>
    {/if}
  </div>
  </div>

  <!--
    A restore whose `sm:connect` failed used to be nothing but this text in a disabled textarea's
    placeholder: the tab stayed unusable for the life of the page and closing it — which detaches
    the desktop — was the only way out. Retrying reconnects under the SAME session key, which is
    what makes it a reattach to the tab's own runspace rather than a new one.
  -->
  {#if connectFailure && !connectFailure.setup}
    <button
      type="button"
      class="connect-retry"
      data-testid="connect-retry"
      title={connectFailure.message}
      onclick={() => restoreStatus.retryConnect(connectFailure.processId, true)}
    >
      Retry connection
    </button>
  {/if}

  {#if busy}
    <span class="executing bar-busy" data-testid="bar-busy">
      <button type="button" class="background-btn" onclick={busy.onBackground} title="Move to background">Background</button>
      {#if busy.control}
        <button
          type="button"
          class="queue-stop-btn"
          class:dismiss={busy.control === 'dismiss'}
          data-testid="queue-stop"
          data-state={busy.control}
          disabled={busy.control === 'stopping'}
          onclick={busy.onStopQueue}
          title={busy.control === 'dismiss'
            ? 'The server did not confirm — dismiss what is still listed as running'
            : 'Stop every running and queued command in this tab'}
        >{stopControlLabel(busy.control, true)}</button>
      {/if}
    </span>
  {/if}

  {#if help.helpVisible && help.commandHelp}
    <CommandHelpPopup
      help={help.commandHelp}
      mode={helpMode(help.commandHelp) ?? 'command'}
      placement={help.helpPlacement}
      maxHeight={help.helpMaxHeight}
      onDismiss={help.dismissCommandHelp}
      onForm={help.openForm}
    />
  {/if}

  <CompletionList {list} {layout} onPick={handleCompletionClick} />
</div>

<style>
  .connect-retry {
    background: var(--bg-secondary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 8px;
    margin-left: var(--spacing-xs);
    cursor: pointer;
    font: inherit;
    font-size: 0.85em;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0 0 0 0);
    white-space: nowrap;
  }

  .reverse-search {
    flex: 0 1 auto;
    min-width: 0;
    max-width: 70%;
    overflow: hidden;
    text-overflow: ellipsis;
    align-self: center;
    margin-right: 6px;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
    color: var(--fg-muted, #9aa);
    white-space: nowrap;
  }
  .reverse-search.failed { color: var(--intent-error, #e06c75); }
  .rs-query { color: var(--fg-primary, #ddd); }

  .entry-question {
    position: absolute;
    left: var(--spacing-md);
    bottom: calc(100% + 4px);
    display: flex;
    gap: 8px;
    align-items: center;
    padding: 4px 8px;
    font-size: calc(12 * var(--px));
    background: var(--bg-elevated, #202124);
    border: 1px solid var(--border, #3c4043);
    border-radius: 4px;
    z-index: 40;
  }

  /* A line of its own at every width: beside the entry, it went to another line and back as the machine button's text
     changed with what was typed. */
  .link-line {
    flex: 1 0 100%;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    min-width: 0;
  }
  .link-note {
    min-width: 0;
    font-size: calc(12 * var(--px, 1px));
    color: var(--fg-secondary);
  }

  .entry-question button {
    background: transparent;
    border: 1px solid var(--border, #3c4043);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
  }

  /* The shell's command entry sits INSET in the console pane's frame — padded in from its edges, bordered and rounded
     — so it reads as part of the shell container, never as a full-bleed strip of the window or of a terminal above. */
  .command-input {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    margin: var(--spacing-xs) var(--spacing-sm) var(--spacing-sm);
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    position: relative;
  }
  .command-input:focus-within { border-color: var(--border-focus); }
  /* Where the next command runs (machine, folder, branch) and the entry share a line. The entry keeps its room: long
     names are cut (the tooltips have them whole). Narrower, the context gets a line of its own, then two (barChars). */
  .bar-context {
    display: flex;
    align-items: flex-start;
    gap: var(--spacing-sm);
    min-width: 0;
    max-width: calc(100% - 20ch);
  }
  .command-input.busy .bar-context, .command-input.connect-failed .bar-context, .command-input.searching .bar-context { max-width: calc(100% - 44ch); }
  .command-input.stacked .bar-context { flex: 1 0 100%; max-width: 100%; }
  .command-input.stacked-twice .bar-context { flex-direction: column; gap: 0; }
  /* A finger's machine button reaches past its line; with other rows above or below, it gets its whole height. */
  .command-input.stacked :global(.target-button.touch) { margin: 0; }
  .command-input.stacked:not(.stacked-twice) .bar-context:has(:global(.target-button.touch)) { align-items: center; }
  .bar-entry {
    display: flex;
    align-items: flex-start;
    gap: var(--spacing-sm);
    flex: 1 1 14ch;
    min-width: min(14ch, 100%);
  }
  /* A history search is above the match it found, or neither could be read. */
  .stacked-twice .bar-entry { flex-wrap: wrap; }
  .stacked-twice .reverse-search { order: -1; flex: 1 0 100%; max-width: 100%; margin-right: 0; }
  /* The last command failed (the daemon's verdict): the bar is tinted with the theme's warning pair and carries a line
     of its own above the prompt, so the next command is not typed believing the last one worked (or that a cd moved
     the shell). The text stays in --text-primary on --intent-warning-bg, which every theme pairs for contrast; the icon
     and border carry the hue. */
  .command-input.command-failed {
    background-color: var(--intent-warning-bg);
    border-color: var(--intent-warning);
  }
  .command-input.command-failed:focus-within { border-color: var(--intent-warning); }
  /* A connect that failed (the setup card or Retry is the way on): the same warning tint, no row of its own. */
  /* The busy tab's queue controls, at the bar's end (Terminal passes them while commands run). */
  .bar-busy {
    margin-left: auto;
    display: inline-flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    align-items: center;
    gap: 6px;
    align-self: center;
  }
  .bar-busy button {
    padding: 1px 10px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font: inherit;
    font-size: 0.8em;
    cursor: pointer;
  }
  .bar-busy button:hover:not(:disabled) { color: var(--fg-primary); border-color: var(--accent-blue); }
  .bar-busy button:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  .bar-busy .queue-stop-btn:hover:not(:disabled) { border-color: var(--stderr); }
  .bar-busy .queue-stop-btn:disabled { cursor: default; opacity: 0.6; }
  .bar-busy .queue-stop-btn.dismiss { color: var(--accent-yellow); border-color: var(--accent-yellow); }
  @media (pointer: coarse) { .bar-busy button { min-height: 36px; } }
  .command-input.connect-failed {
    background-color: var(--intent-warning-bg);
    border-color: var(--intent-warning);
  }
  /* At the top of the frame (Settings → input position) the same inset, its margins mirrored. */
  .command-input.at-top { margin: var(--spacing-sm) var(--spacing-sm) var(--spacing-xs); }

  .prompt {
    /* The brand's prompt (the docs site's illustrations): a ❯ in the accent. */
    color: var(--accent);
    white-space: nowrap;
    font-size: 0.9em;
    /* Align prompt with first line of textarea */
    padding-top: var(--spacing-xs);
    line-height: 1.4;
  }

  /* Hint shown when the command input is not focused: the key combo to focus it. */
  .focus-hint {
    position: absolute;
    /* Above the textarea (z-index 1, full width): beneath it, a click on a hint was the textarea's. */
    z-index: 2;
    top: 50%;
    right: 0;
    max-width: 100%;
    overflow: hidden;
    transform: translateY(-50%);
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 2px 8px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.75em;
    cursor: pointer;
    opacity: 0.7;
    transition: opacity 0.15s ease, color 0.15s ease;
  }

  /* Beside a line already typed a hint keeps to the bottom: its middle would cover the middle of several lines. */
  .focus-hint.beside-line, .param-hints, .enhanced-hint {
    top: auto;
    bottom: 0;
    transform: none;
  }

  /* Wide enough to lie over the middle of a short entry: every click there is the entry's. */
  .way-to-entry { pointer-events: none; cursor: text; }

  .focus-hint:hover {
    opacity: 1;
    color: var(--fg-primary);
  }

  .focus-hint kbd {
    padding: 1px 5px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background-color: var(--bg-secondary);
    color: var(--fg-secondary);
    font-size: 0.95em;
    line-height: 1.3;
  }

  .focus-hint-label {
    white-space: nowrap;
  }
  /* A short entry has room for one text: the way out is its keys alone (the tooltip says the rest) and stands where
     "Enter command..." would. Beside a line already typed there is none, and what is only a tip goes. */
  @container command-entry (max-width: 44em) {
    .idle-hint { display: none; }
    /* Half of it holds one key and what that does, not two. */
    .enhanced-hint .other { display: none; }
    /* Beside a line left in it the way out is its keys alone: with the words it lay over that line. */
    .focus-hint.beside-line .focus-hint-label { display: none; }
  }
  @container command-entry (max-width: 28em) {
    .focus-hint-label { display: none; }
    .focus-hint { padding: 0; }
    .focus-hint kbd { padding: 0; border: 0; }
    .focus-hint.beside-line, .param-hints, .enhanced-hint { display: none; }
    .input-wrapper:has(> [data-testid='focus-hint']) > .entry-placeholder { visibility: hidden; }
  }

  .input-wrapper {
    flex: 1;
    min-width: 0;
    container: command-entry / inline-size;
    position: relative;
    display: flex;
    align-items: flex-start;
  }

  /* The overlay must be a pixel-exact mirror of the textarea's TEXT BOX, not merely
     of its font. Every box-level property — padding, line-height, wrapping, the
     scrollbar gutter — lives here, on the same kind of block the textarea is, so the
     phantom suffix continues the caret's line instead of floating above it. Padding
     and line-height used to sit on the inner <span>s, where vertical padding on an
     inline box contributes nothing to layout: the mirrored text sat one --spacing-xs
     higher than the real text, and the phantom span (which set neither) sat on a third
     baseline again. */
  .input-overlay {
    position: absolute;
    inset: 0;
    pointer-events: none;
    overflow: hidden;
    font-family: var(--font-mono);
    font-size: var(--font-size);
    line-height: 1.4;
    padding: var(--spacing-xs) 0;
    white-space: pre-wrap;
    overflow-wrap: break-word;
    /* Reserve the gutter unconditionally on both boxes. The textarea grows to 10 rows
       and then scrolls; without a stable gutter its content width shrinks the moment
       the scrollbar appears, and the mirror — which has no scrollbar — wraps a
       character later than the real text from that line on. The gutter's WIDTH follows
       scrollbar-width, so it must be `thin` here as on the textarea: with the default,
       the mirror reserved a classic ~15px gutter against the textarea's thin one and
       wrapped a few characters early, which pushed the ghost onto the wrong line. */
    scrollbar-gutter: stable;
    scrollbar-width: thin;
  }

  .input-mirror {
    color: transparent;
  }

  .phantom-text {
    color: var(--fg-muted);
    opacity: 0.5;
  }

  .input {
    flex: 1;
    min-width: 0;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: var(--font-size);
    line-height: 1.4;
    outline: none;
    padding: var(--spacing-xs) 0;
    position: relative;
    z-index: 1;
    resize: none;
    field-sizing: content;
    max-height: calc(1.4em * 10);
    overflow-y: auto;
    scrollbar-gutter: stable;
    scrollbar-width: thin;
    scrollbar-color: var(--fg-muted) transparent;
  }

  .input::placeholder {
    color: var(--fg-muted);
  }
  /* The entry is as high as its text, the placeholder's too: one that wrapped made the bar drop a line at the first key. */
  .input:enabled::placeholder {
    white-space: nowrap;
    overflow: hidden;
    color: transparent;
  }
  /* The same words, drawn: a textarea cuts its own placeholder in the middle of a word, whatever `text-overflow` says. */
  .entry-placeholder {
    position: absolute;
    inset: 0 0 auto;
    padding: var(--spacing-xs) 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    pointer-events: none;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: var(--font-size);
    line-height: 1.4;
  }

  /* Connecting is the terminal's own business: muted, still text with the elapsed time (withConnectElapsed), never the
     accent colour or a pulse — orange and throbbing are reserved for "you must act". */
  .input.connecting::placeholder {
    color: var(--fg-muted);
  }

  .input:disabled {
    opacity: 1;
    cursor: wait;
  }

  .connecting-prompt {
    display: flex;
    align-items: center;
    padding-top: var(--spacing-xs);
  }

  /* One small spinner in the line, in the muted colour. A transform, so the compositor turns it; the animation budget
     stops it after its first seconds (the elapsed time keeps saying the connect is still going). */
  .connecting-spinner {
    width: 9px;
    height: 9px;
    border-radius: 50%;
    border: 1.5px solid color-mix(in srgb, var(--fg-muted) 35%, transparent);
    border-top-color: var(--fg-muted);
    animation: connecting-turn 0.9s linear infinite;
  }

  @keyframes connecting-turn {
    to { transform: rotate(360deg); }
  }

  @media (prefers-reduced-motion: reduce) {
    .connecting-spinner { animation: none; }
  }

  /* These two never take more than half the entry: the rest is for the line being typed. */
  .enhanced-hint { max-width: 50%; pointer-events: none; }
  .enhanced-hint .focus-hint-label { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .enhanced-hint kbd { flex: none; }
  /* The needed ones come first. */
  .param-hints { max-width: 50%; gap: 4px; pointer-events: auto;
    /* One line of whole buttons: one that does not fit goes to a second line, which is not shown. */
    flex-wrap: wrap; align-content: flex-start; box-sizing: border-box; height: calc(max(15 * var(--px) + 2px, var(--tap)) + 6px); }
  .param-hint { background: none; border: 1px solid var(--border-color, #444); border-radius: 3px; color: inherit; opacity: 0.75;
    font-family: var(--font-mono, monospace); font-size: calc(11 * var(--px)); padding: 0 5px; cursor: pointer; flex-shrink: 0; white-space: nowrap; max-width: 100%; overflow: hidden; text-overflow: ellipsis; box-sizing: border-box; height: calc(15 * var(--px) + 2px); line-height: calc(15 * var(--px)); }
  .param-hint.needed { border-color: var(--ansi-yellow, #dd8); opacity: 1; }
  .param-type { opacity: 0.55; }
</style>
