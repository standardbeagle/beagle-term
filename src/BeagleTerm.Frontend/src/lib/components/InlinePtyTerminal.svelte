<script lang="ts">
  /**
   * InlinePtyTerminal — renders a PTY session inline within an ExecutionBlock.
   *
   * DESKTOP SWITCH: a live terminal now SURVIVES a desktop switch. Desktops
   * are CSS-hidden (App.svelte), not unmounted, and each desktop's Terminal
   * renders its OWN execution list via desktopStore.executionsForDesktop — so
   * switching desktops no longer swaps this block's keyed {#each} entry and the
   * component (and its PTY) stays mounted and alive.
   *
   * STILL DESTROYED (component unmount → recreate): switching the FOREGROUND
   * PROCESS within a desktop, or removing the execution. Across those, DOM
   * storage (dataset attributes, inline styles, component-local variables) is
   * NOT preserved — any state that must survive MUST live in the desktopStore
   * via ExecutionRenderState, never in the DOM.
   *
   * Preserved via ExecutionRenderState:
   *   - shrunkHeight: pixel height after an exited terminal shrinks to fit
   *   - screen: the terminal's serialized screen, taken at exit and at teardown. A COMPLETED
   *     block has no process to re-attach to, so its remount replays this into a read-only
   *     terminal — before, it remounted as an empty box where its output had been.
   *
   * UNMOUNT NEVER KILLS THE PROCESS. The session lives in the session server
   * (tmux model) and outlives this component; a remount for a still-running
   * session receives attachSessionId (Terminal.svelte remembers it per execution)
   * and re-attaches — the server paints the current screen — instead of
   * respawning. Killing is an explicit act (Ctrl+L clear, tab close, desktop
   * shutdown) owned by the caller, mirroring the `!sess.active` guard the agent
   * chats use. Before this, switching PowerShell tabs within a desktop unmounted
   * every inline terminal of the old tab and the cleanup killed each live one.
   */
  import { onMount } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  import { secretBadges } from '$lib/stores/secret-badges.svelte';
  import { terminalFiles } from '$lib/stores/terminal-files.svelte';
  import { inputLatency } from '$lib/terminal/input-latency-reporter';
  import { drawPieces } from '$lib/terminal/screen-text-dom';
  import { loadXterm, type XtermModule } from '$lib/terminal/xterm-loader';
  import { typographyStore } from '$lib/theme/typography.svelte';
  import type { ExecutionRenderState } from '$lib/types';
  import { bufferText, registerCopySource } from '$lib/utils/block-copy';
  import { describeLoadError } from '$lib/utils/lazy-module';
  import { isTouchFirst } from '$lib/utils/link-actions';
  import { createPtyInstance } from '$lib/utils/pty-setup';
  import { terminalTakesKey } from '$lib/utils/terminal-focus';
  import DrainHoldStrip from './DrainHoldStrip.svelte';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import SlotWaitStrip from './SlotWaitStrip.svelte';
  import TypingAtCursor from './TypingAtCursor.svelte';
  import UnreadTypingStrip from './UnreadTypingStrip.svelte';
  import ChatAttachmentList from './ai/ChatAttachmentList.svelte';
  import { createPtyBlock, type BlockProps, type PtyProps } from './inline-pty/block.svelte';
  import { createCardWindow, type CardWindow } from './inline-pty/card-window.svelte';
  import { createDroppedFiles } from './inline-pty/dropped-files.svelte';
  import { createHeightDrag } from './inline-pty/height-drag.svelte';
  import { createKeptScreen, type KeptScreen } from './inline-pty/kept-screen.svelte';
  import { createLinks, type Links } from './inline-pty/links';
  import { createLiveFit, type LiveFit } from './inline-pty/live-fit.svelte';
  import { createOutput, type Output } from './inline-pty/output.svelte';
  import { createProgramContext } from './inline-pty/program-context';
  import { createProgramExit, type ProgramExit } from './inline-pty/program-exit';
  import { startSession, type PtySession } from './inline-pty/session';
  import { createSizing } from './inline-pty/sizing.svelte';
  import { createSpawnClaim } from './inline-pty/spawn-claim';
  import { createTyping } from './inline-pty/typing.svelte';
  import { createWaits } from './inline-pty/waits.svelte';

  let {
    command, args = [], psSessionId: _psSessionId, attachSessionId, sessionManagerId, cwd, cwdOf, respawnOf, continueOf,
    fromCommand = false, executionId, ownerProcessId = null, isFullscreen = false, completed = false,
    refreshToken = 0,
    onSessionCreated, onSessionExited, onFocus, onBlur, cardSize = null, onUserSized, submittedAt, untyped = false
  }: PtyProps = $props();
  const blockProps: BlockProps = {
    get command() { return command; },
    get args() { return args; },
    get attachSessionId() { return attachSessionId; },
    get sessionManagerId() { return sessionManagerId; },
    get cwd() { return cwd; },
    get cwdOf() { return cwdOf; },
    get respawnOf() { return respawnOf; },
    get continueOf() { return continueOf; },
    get fromCommand() { return fromCommand; },
    get submittedAt() { return submittedAt; },
    get untyped() { return untyped; },
    get executionId() { return executionId; },
    get ownerProcessId() { return ownerProcessId; },
    get isFullscreen() { return isFullscreen; },
    get completed() { return completed; },
    get refreshToken() { return refreshToken; },
    get onSessionCreated() { return onSessionCreated; },
    get onSessionExited() { return onSessionExited; },
    get onFocus() { return onFocus; },
    get onBlur() { return onBlur; },
    get cardSize() { return cardSize; },
    get onUserSized() { return onUserSized; },
  };

  // The parts of the block, in this order: their effects run in the order they are made.
  const block = createPtyBlock(blockProps);
  const waits = createWaits(block, blockProps);
  const typing = createTyping(block, blockProps, { handleExit: (code) => exit.handleExit(code) });
  secretBadges.ensureSubscribed();

  /**
   * `live` / `ended` for a read-only terminal (the daemon's word, readonly-terminals.svelte.ts). Its
   * cursor is drawn as a still underline that vanishes when unfocused: nothing typed here goes anywhere.
   */
  const readonlyState = $derived(readonlyTerminals.stateOf(block.processId));
  $effect(() => {
    if (!readonlyState || !block.pty) return;
    const options = block.pty.terminal.options;
    options.cursorBlink = false;
    options.cursorStyle = 'underline';
    options.cursorInactiveStyle = 'none';
  });
  const links: Links = createLinks(block, blockProps, { get readonly() { return !!readonlyState; }, get textShown() { return kept.textShown; } });
  const touchFirst = isTouchFirst();
  const programContext = createProgramContext(block, blockProps);
  const sizing = createSizing(block, blockProps, { growLiveFit: () => fit.growLiveFit(), takeGpuForBox: () => output.takeGpuForBox() });
  const kept: KeptScreen = createKeptScreen(block, blockProps, { linkContext: links.linkContext });
  const fit: LiveFit = createLiveFit(block, blockProps, { get card() { return card; } });
  const output: Output = createOutput(block, waits, fit);
  const card: CardWindow = createCardWindow(block, blockProps, fit);
  const dropped = createDroppedFiles(block, blockProps, waits, typing, output);
  const exit: ProgramExit = createProgramExit(block, blockProps, output, kept, fit, card, dropped, {
    get record() { return endedBefore; },
    stopFollowingBox
  });
  const textTheme = $derived(kept.textTheme);
  const claim = createSpawnClaim(block, blockProps, typing);

  function handleContainerClick() {
    if (block.exited) return;
    block.focused = true;
    block.pty?.terminal.focus();
    blockProps.onFocus?.();
  }

  /**
   * The focus ring follows real focus. Escape used to be the only thing that cleared it (by
   * blurring the terminal), which also kept Escape from ever reaching the program; now leaving
   * is by mouse or the reserved chord, and whichever it is, focus leaving the block clears it.
   * Nothing is refocused here — focus already went where the user sent it.
   */
  function handleFocusIn(event: FocusEvent) {
    if (block.exited || block.focused) return;
    if (!(event.target instanceof Node) || !block.containerRef?.contains(event.target)) return;
    block.focused = true;
    blockProps.onFocus?.();
  }

  function handleFocusOut(event: FocusEvent) {
    const next = event.relatedTarget;
    if (next instanceof Node && block.wrapperRef?.contains(next)) return;
    if (!block.focused) return;
    block.focused = false;
    blockProps.onBlur?.();
  }

  let resizeObserver: ResizeObserver | null = null;
  /** From the moment the program is known: the first report is the box as it is, so nothing before it is missed. */
  function followBox() {
    const { containerRef } = block;
    if (block.destroyed || resizeObserver || !containerRef || !block.processId) return;
    resizeObserver = new ResizeObserver(() => sizing.handleResize());
    resizeObserver.observe(containerRef);
  }
  function stopFollowingBox() {
    resizeObserver?.disconnect();
    resizeObserver = null;
  }

  /** Its program had ended when the block was mounted. */
  let endedBefore = false;

  onMount(() => {
    let session: PtySession | null = null;
    endedBefore = blockProps.completed;
    /** What is kept of such a block when it is older than the end: drawn if the daemon has no last screen. */
    let olderScreen: ExecutionRenderState['screen'];

    const teardown = () => {
      claim.handOver();
      block.destroyed = true;
      sizing.dispose();
      exit.dispose();
      fit.dispose();
      // What the gate still holds goes into the terminal before its screen is captured below.
      output.dispose();
      claim.dispose();
      session?.dispose();
      typing.dispose();
      resizeObserver?.disconnect();
      // What is on screen, for a remount that finds the block completed: its process may exit
      // while nothing is mounted (the store ends the block then), and an exit whose shrink this
      // teardown just cancelled never saved it. A still-running block re-attaches instead and
      // the server repaints it, so for that one this is never read.
      //
      // Taken now (the terminal is disposed below) but WRITTEN after this batch: a teardown reads
      // `$state` as it was before the batch, so a write from here would find a block that was just
      // removed (Ctrl+L, a close) still in its process state and copy it back in — a live block
      // resurrected from nothing. A microtask runs once the flush has committed, when a removed
      // block is really gone and the write finds nothing to update.
      // A block that had ended before it was mounted and still waits for its last screen has nothing to save: what is
      // kept is better than its empty terminal.
      if (!kept.screenSaved && (block.exited || !endedBefore)) {
        const taken = kept.captureScreen();
        const screen: ExecutionRenderState['screen'] = taken && !block.exited ? { ...taken, midRun: true } : taken;
        const executionId = blockProps.executionId;
        if (screen) queueMicrotask(() => desktopStore.updateExecutionRenderState(executionId, { screen }));
      }
      programContext.dispose();
      // Deliberately no kill here: an unmount is a detach, never a close. See the header —
      // the process is server-owned and the next mount re-attaches to it. The kill happens
      // where the execution block is removed (execution-actions.removeExecutions), which is the
      // only act that actually ends it.
      block.pty?.dispose();
      block.pty = null;
    };

    if (blockProps.completed) {
      const renderState = desktopStore.getExecutionRenderState(blockProps.executionId);
      const screen = renderState?.screen;
      // Its program ended while the block was off the screen: what is kept is older than its end, so the daemon is asked
      // for the last screen, as for a block nothing was kept of. The older one is drawn when the daemon has none.
      const outdated = !!screen?.midRun && !!blockProps.attachSessionId;
      if (outdated) olderScreen = screen;
      if (!outdated && renderState?.shrunkHeight && block.wrapperRef) {
        block.wrapperRef.style.height = renderState.shrunkHeight;
        block.wrapperRef.style.minHeight = 'auto';
        block.exited = true;
      }
      // The process is gone, so there is nothing to attach to: the block's contents are the
      // screen it was left with. Replayed read-only; the store already holds it.
      if (screen && !outdated) {
        block.exited = true;
        kept.screenSaved = true;
        loadXterm().then(
          (xterm) => { if (!block.destroyed) kept.replayScreen(xterm, screen); },
          (cause: unknown) => { console.warn('[pty] terminal emulator failed to load', cause); }
        );
      }
      // Its program ended before the block was drawn (a quick one, a busy window): nothing was ever kept here, and the
      // daemon still has the last screen (EndedScreens). It is asked for below, by the attach any block makes.
      if (!outdated && (screen || renderState?.shrunkHeight || !blockProps.attachSessionId)) return teardown;
    }

    if (!blockProps.sessionManagerId && !blockProps.attachSessionId) {
      throw new Error('InlinePtyTerminal requires sessionManagerId or attachSessionId');
    }

    // The emulator is a lazily loaded chunk (see xterm-loader.ts). Everything below — the
    // terminal, the layout pass that spawns or attaches, the subscriptions — starts once it has
    // landed, in the order it always ran, so no process exists for this block before the
    // terminal that will draw it does. An unmount while it loads starts nothing.
    loadXterm().then(
      (xterm) => {
        if (!block.destroyed) startTerminal(xterm);
      },
      (cause: unknown) => {
        if (block.destroyed) return;
        console.error('[pty] terminal emulator failed to load', cause);
        waits.spawnFailure = `Terminal failed to load: ${describeLoadError(cause)}`;
        // A spawn that never went out ends the block, as a refused spawn does. An attach does
        // not: its process is alive on the server, and the next mount retries the load.
        if (!blockProps.attachSessionId) {
          block.exited = true;
          blockProps.onSessionExited?.('', -1);
        }
      }
    );

    function startTerminal(xterm: XtermModule) {
      block.pty = createPtyInstance(xterm, block.containerRef, (event) => {
        // A focused terminal is a keyboard sink; the one chord that is still the app's is refused
        // here (terminal-focus.ts). Escape in particular is the program's — vim's normal mode,
        // Claude Code's interrupt — and must never be taken as "leave the terminal".
        // Copy/paste chords and keys xterm leaves unclaimed are handled for every terminal in
        // createPtyInstance (pty-setup.ts).
        return terminalTakesKey(event);
      }, {
        onCwd: (cwd) => programContext.reportContext({ cwd }),
        onTitle: (title) => programContext.reportContext({ title }),
        ...links.linkContext(),
        // A file pasted or dropped here (a screenshot, a PDF, …) goes to this terminal's host; its path is what
        // the program gets, typed as the host says to type it.
        onAttachFiles: (files, folders) => terminalFiles.attach(dropped.filesTerminal, dropped.filesManager(), files, folders),
        onFilesBesideText: (files) => terminalFiles.offer(dropped.filesTerminal, dropped.filesManager(), files),
      });
      const { pty } = block;
      if (endedBefore) pty.terminal.options.disableStdin = true;
      output.watchGpuVisibility();
      const questionAnswers = output.open(pty, () => { if (block.processId) session?.resyncFromScreen(block.processId, 'gap'); });
      session = startSession(block, blockProps, waits, typing, sizing, kept, fit, output, exit, { ended: endedBefore, olderScreen, followBox });
      typing.listen(pty.terminal, questionAnswers);
      claim.take(pty, endedBefore);
    }

    return teardown;
  });

  // While its text is on a canvas, a copy across blocks asks for it here (block-copy.ts). Once the
  // finished block is shown as text, the text in the DOM is what a selection takes, partly or whole.
  $effect(() => {
    if (!block.wrapperRef || kept.textShown) return;
    return registerCopySource(block.wrapperRef, () => (block.pty ? bufferText(block.pty.terminal.buffer.active) : ''));
  });
  const drag = createHeightDrag(block, blockProps, fit, card);
</script>

<UnreadTypingStrip {executionId} />

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="inline-pty"
  class:fullscreen={isFullscreen}
  class:focused={block.focused}
  class:exited={block.exited}
  class:fits-view={!block.exited && !isFullscreen && !drag.userSized}
  class:card-glance={card.cardShown === 'glance'}
  data-card-size={card.cardShown ?? undefined}
  style:--pty-bg={textTheme.background}
  style:--pty-fg={textTheme.foreground}
  bind:this={block.wrapperRef}
  onclick={handleContainerClick}
  onfocusin={handleFocusIn}
  onfocusout={handleFocusOut}
  onkeydowncapture={(e) => { if (e.key === 'Enter' && block.containerRef.contains(e.target as Node)) terminalFiles.offer(dropped.filesTerminal, dropped.filesManager(), []); }}
>
  <!--
    A pane whose process another window holds goes quiet with nothing on screen to say so — the
    daemon refused this window's attach and the block keeps rendering as if it were live. The
    marker is where the user finds out, and where the takeover lives.
  -->
  {#if block.processId}
    <PaneInterruptionMarker sessionId={block.processId} {sessionManagerId} />
  {/if}
  <!-- SPEC §8.2: the secrets this process was started with (names only, from the daemon). -->
  {#if secretBadges.namesFor(block.processId).length + secretBadges.withheldFor(block.processId).length > 0}
    {@const secretNames = secretBadges.namesFor(block.processId)}
    {@const withheld = secretBadges.withheldFor(block.processId)}
    {@const secretText = [
      secretNames.length > 0 ? `Started with secrets: ${secretNames.join(', ')}.` : '',
      withheld.length > 0 ? `Not given to this agent: ${withheld.join(', ')}. It can use one with bctl secret run; to give it to agents always, change its delivery in Settings > Secrets.` : ''
    ].filter(Boolean).join(' ')}
    <span class="secret-badge" class:withheld={secretNames.length === 0} role="img" data-testid="pty-secret-badge"
      aria-label={secretText} title={secretText}>🔑</span>
  {/if}
  <!-- In the flow, above the terminal: the live fit counts what sits above the terminal, so the
       block grows to show it, and it is gone the moment the program draws. -->
  {#if waits.linkNews}
    <div class="remote-link" class:lost={waits.linkNews.link === 'lost'} role="status" aria-live="polite" data-testid="pty-remote-link"
      data-link={waits.linkNews.link}>{waits.linkNews.text}</div>
  {/if}
  {#if waits.drainHeld && waits.slotCorrelationId}
    <DrainHoldStrip correlationId={waits.slotCorrelationId} program={block.programName} />
  {:else if waits.slotWaiting && waits.slotCorrelationId}
    <SlotWaitStrip correlationId={waits.slotCorrelationId} program={block.programName} />
  {:else if waits.waiting}
    <div class="pty-waiting" role="status" aria-live="polite" data-testid="pty-waiting">
      <span class="pty-waiting-dots" aria-hidden="true"><i></i><i></i><i></i></span>
      <span class="pty-waiting-label">{waits.waitLabel}</span>
    </div>
  {/if}
  <div class="pty-container" class:behind-text={kept.textShown} class:readonly={!!readonlyState}
    data-readonly={readonlyState} bind:this={block.containerRef}></div>
  {#if dropped.filesTerminal && !block.exited}
    <!-- Over the terminal, not in the flow: a small file is there for a moment, and the program must not be resized for it. -->
    <div class="pty-files" data-testid="pty-files"><ChatAttachmentList attachments={terminalFiles.of(dropped.filesTerminal)} /></div>
  {/if}
  {#if block.processId && typing.boundTerminal && !block.exited}
    <TypingAtCursor processId={block.processId} terminal={typing.boundTerminal} wrapper={block.wrapperRef} ahead={typing.echoAhead?.letters ?? null}
      onalldrawn={() => { if (block.processId) inputLatency.outputParsed(block.processId); }} />
  {/if}
  {#if touchFirst && !isFullscreen && card.cardShown !== 'glance'}
    <!-- A touch-first display has no hover and no right click: this is its way to the screen's links and their menu.
         A 3-line glance is lower than the button, and its first tap opens it to its full size: the button comes then. -->
    <button type="button" class="pty-links-button" data-testid="pty-links-button" aria-label="Links on this screen"
      title="Links on this screen" onclick={(e) => { e.stopPropagation(); links.linksButton(e); }}>⋯</button>
  {/if}
  {#if kept.textShown && kept.pieces}
    {@const pieces = kept.pieces}
    <!-- One terminal row per line; the breaks are text nodes so a selection's text has them. A break
         the terminal made by wrapping is marked, so a copy rejoins the line (block-copy.ts). Its links are
         real ones, with their own keys; the handlers here only catch their clicks. -->
    <!-- svelte-ignore a11y_click_events_have_key_events -->
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <pre
      class="pty-text"
      data-testid="pty-text"
      style:font-family={typographyStore.current.monoFamily}
      style:font-size="{typographyStore.current.terminalSize}px"
      style:line-height={kept.textLineHeight > 0 ? `${kept.textLineHeight}px` : null}
      style:background={textTheme.background}
      style:color={textTheme.foreground}
      onclick={links.openTextLink}
      oncontextmenu={links.textLinkMenu}
      {@attach (pre) => drawPieces(pre, pieces)}
    ></pre>
  {/if}
  {#if waits.spawnFailure}
    <div class="spawn-failure" role="alert">{waits.spawnFailure}</div>
  {/if}
  {#if !isFullscreen}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div
      class="pty-resize-handle"
      class:resizing={drag.resizingHeight}
      onmousedown={drag.handleHeightResizeStart}
      title="Drag to resize terminal"
    ></div>
  {/if}
</div>

<style>
  .pty-links-button {
    position: absolute;
    top: 4px;
    right: 4px;
    z-index: 3;
    min-width: 36px;
    min-height: 36px;
    border-radius: 6px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 18px;
    line-height: 1;
  }
  .pty-files {
    position: absolute;
    top: 0;
    right: 0;
    z-index: 7;
    max-width: 100%;
  }
  .pty-files :global(.attachments) {
    padding-bottom: var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 0 0 0 6px;
  }
  .secret-badge {
    position: absolute;
    top: 2px;
    right: 6px;
    z-index: 6;
    font-size: 11px;
    line-height: 1;
    opacity: 0.7;
    cursor: default;
    user-select: none;
  }
  .secret-badge.withheld { filter: grayscale(1); }

  /* Inside a selection that runs across blocks: the canvas cannot show the highlight, so the block does. */
  .inline-pty:global(.copy-selected)::after {
    content: '';
    position: absolute;
    inset: 0;
    background: color-mix(in srgb, var(--accent-blue) 22%, transparent);
    pointer-events: none;
    z-index: 5;
  }

  .pty-resize-handle {
    position: absolute;
    left: 0;
    right: 0;
    bottom: 0;
    height: 6px;
    cursor: ns-resize;
    z-index: 6;
  }

  .pty-resize-handle:hover,
  .pty-resize-handle.resizing {
    background-color: var(--accent, #4a9eff);
    opacity: 0.5;
  }

  .spawn-failure {
    padding: 6px 10px;
    color: var(--intent-error);
    background-color: var(--intent-error-bg);
    border-top: 1px solid var(--border-color);
    font-size: 12px;
    white-space: pre-wrap;
  }

  /* A 3-line glance of a card that is not in front: a click or focus brings it to the focused size. */
  .inline-pty.card-glance {
    cursor: pointer;
    border-style: dashed;
  }

  .inline-pty {
    position: relative;
    height: 500px;
    min-height: 100px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    overflow: hidden;
    margin: var(--spacing-xs) 0;
    transition: border-color 0.15s;
  }

  .remote-link {
    padding: 3px 8px;
    font-size: calc(11 * var(--px));
    color: var(--fg-muted);
    overflow-wrap: anywhere;
  }

  .remote-link.lost { color: var(--tx-error); }

  .pty-waiting {
    display: flex;
    align-items: center;
    gap: 8px;
    height: 22px;
    padding: 0 8px;
    font-size: 11px;
    color: var(--fg-muted);
    overflow: hidden;
    white-space: nowrap;
  }

  .pty-waiting-dots {
    display: inline-flex;
    gap: 3px;
  }

  .pty-waiting-dots i {
    width: 5px;
    height: 5px;
    border-radius: 50%;
    background: var(--accent-blue, var(--accent, #4a9eff));
    animation: pty-waiting-pulse 1.1s ease-in-out infinite;
  }

  .pty-waiting-dots i:nth-child(2) { animation-delay: 0.15s; }
  .pty-waiting-dots i:nth-child(3) { animation-delay: 0.3s; }

  @keyframes pty-waiting-pulse {
    0%, 80%, 100% { opacity: 0.25; transform: scale(0.8); }
    40% { opacity: 1; transform: scale(1); }
  }

  @media (prefers-reduced-motion: reduce) {
    .pty-waiting-dots i { animation: none; opacity: 0.7; }
  }

  /* Fills its box (a full-screen block, a docked panel, a pane of a layout) to the bottom edge:
     no fixed height and no minimum leak in, and the fraction of a row the fit leaves under the
     last row is the terminal's own background, never the app's (pty-fill.test.ts). */
  .inline-pty.fullscreen {
    height: auto;
    flex: 1 1 0;
    min-height: 0;
    background: var(--pty-bg, transparent);
    border: none;
    border-radius: 0;
    margin: 0;
  }

  /* No taller than its pane shows under the terminal's title bar, so the first row of a full-screen program is in
     sight (the title bar sticks to the pane's top, over whatever is scrolled there). The container too: it has a
     height of its own while the block grows with its output, and its size is the program's.
     --view-height, --shelf-took: terminal/follow-end.svelte.ts. Taken off: the title bar, the card's two borders and a touch bar's
     extra pixel, this box's two margins, and the card's margin below. */
  .inline-pty.fits-view {
    --fit: max(100px, calc(var(--view-height, 100000px) + var(--shelf-took, 0px) - 28 * var(--px) - 3px
      - 2 * var(--spacing-xs) - var(--spacing-sm)));
    max-height: var(--fit);
  }
  .inline-pty.fits-view > .pty-container { max-height: calc(var(--fit) - 2px); }

  .inline-pty.focused {
    border-color: var(--accent-blue);
  }

  /* Visible below (a marker under the rows is not cut off), clipped across: a record is drawn at the
     width it ran at, and spilling sideways made the whole output scroll horizontally. */
  .inline-pty.exited {
    opacity: 0.8;
    min-height: 0;
    overflow-x: clip;
    overflow-y: visible;
  }

  /* Read-only: the pointer says so too (selection and scrolling still work). */
  .pty-container.readonly :global(.xterm-screen) {
    cursor: default;
  }

  .pty-container {
    width: 100%;
    height: 100%;
    background: var(--pty-bg, transparent);
    overflow: hidden;
    contain: strict;
    position: relative;
  }

  .exited .pty-container {
    contain: none;
    overflow: visible;
  }

  /* Kept in the layout at its size, so swapping the canvas for the text moves nothing. */
  .pty-container.behind-text {
    visibility: hidden;
  }

  .pty-text {
    position: absolute;
    inset: 0;
    margin: 0;
    padding: 0;
    /* A record, not a scroller (as xterm's own scrollbar below): the block is sized to its rows, and
       a scroller here nested a second pair of scrollbars inside the output's whenever the text was a
       fraction wider than the block. The text stays whole for selection and copy. */
    overflow: hidden;
    white-space: pre;
    tab-size: 8;
    user-select: text;
    cursor: text;
    font-variant-ligatures: none;
  }

  .pty-text :global(a) {
    color: inherit;
    text-decoration: underline dotted;
    cursor: pointer;
  }

  .pty-text :global(a:hover) {
    text-decoration-style: solid;
  }

  /* OSC 133;D exit-status dot: a thin bar down the left edge of the finished command's prompt line. */
  .pty-container :global(.cmd-status) {
    border-left: 3px solid transparent;
    pointer-events: auto;
  }
  .pty-container :global(.cmd-ok) {
    border-left-color: #3fb950;
  }
  .pty-container :global(.cmd-fail) {
    border-left-color: #f85149;
  }

  .inline-pty:not(.exited) .pty-container :global(.xterm) {
    position: absolute;
    inset: 0;
  }

  /* An ended block is a record, not a scroller: xterm's own scrollbar (styled in global.css) is hidden. */
  .exited .pty-container :global(.xterm-scrollable-element > .scrollbar) {
    display: none;
  }
</style>
