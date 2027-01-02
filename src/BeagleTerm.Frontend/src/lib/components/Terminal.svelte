<script lang="ts">
  import { onMount, setContext, flushSync } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { assistOn, assistTips } from '$lib/stores/assist-preferences.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
  import type { ConsoleLive } from '$lib/stores/console-live-items';
  import { consoleStore, cliOf } from '$lib/stores/console.svelte';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
  import { inlinePtyProcessOf } from '$lib/stores/desktop-shared';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { EnhanceKey, ExecutionTarget } from '$lib/stores/execution-actions.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { observeVisibility } from '$lib/stores/live-shelf.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { closeTerminalBlockAct } from '$lib/stores/process-close';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { processRingFlow } from '$lib/stores/process-identity';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { placeNotReady } from '$lib/stores/prompt-place';
  import { ptyRouteFor } from '$lib/stores/pty-route';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { restoreResults } from '$lib/stores/restore-results.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { terminalFiles } from '$lib/stores/terminal-files.svelte';
  import { openMessages, terminalIdsOf } from '$lib/stores/terminal-marks';
  import type { Execution } from '$lib/types';
  import { classifyUnknownSlashCommand, runsAtPrompt, slashHelpText } from '$lib/utils/ai-commands';
  import { lastOutputLine as lastLineOf, failureTail as failureTailOf } from '$lib/utils/console-list';
  import { queueStopControl } from '$lib/utils/execution-stop';
  import { plainInstead, sendHelper } from '$lib/utils/first-install';
  import { isFirstInstall } from '$lib/utils/first-install-text';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { frontKindOf } from '$lib/utils/placeholder';
  import { highlightsQuestion } from '$lib/utils/question-placement';
  import { lineFor } from '$lib/utils/start-found';
  import { isPaneNavChord, inPaneLayout, shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { unreadWords } from '$lib/utils/unread-messages';
  import AcpAgentPicker from './AcpAgentPicker.svelte';
  import AgentHost from './AgentHost.svelte';
  import BrowserHost from './BrowserHost.svelte';
  import CommandInput from './CommandInput.svelte';
  import ConnectionDoctor from './ConnectionDoctor.svelte';
  import ConsoleDropBar from './ConsoleDropBar.svelte';
  import ConsoleHeader from './ConsoleHeader.svelte';
  import ContextMenu from './ContextMenu.svelte';
  import type { ContextMenuItem } from './ContextMenu.svelte';
  import DropZone from './DropZone.svelte';
  import EndedProcessBar from './EndedProcessBar.svelte';
  import EndedTileActions from './EndedTileActions.svelte';
  import ExecutionBlock from './ExecutionBlock.svelte';
  import FirstInstallCard from './FirstInstallCard.svelte';
  import HostSetupCard from './HostSetupCard.svelte';
  import LiveShelf from './LiveShelf.svelte';
  import PaneCloseButton from './PaneCloseButton.svelte';
  import PaneControls from './PaneControls.svelte';
  import PaneCorner from './PaneCorner.svelte';
  import PaneGlance from './PaneGlance.svelte';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import PaneSplitButtons from './PaneSplitButtons.svelte';
  import PaneTabs from './PaneTabs.svelte';
  import PanelHost from './PanelHost.svelte';
  import StartPage from './StartPage.svelte';
  import StateRing from './StateRing.svelte';
  import TileHeader from './TileHeader.svelte';
  import TileMoveButton from './TileMoveButton.svelte';
  import WaitingTile from './WaitingTile.svelte';
  import ViewerHost from './ViewerHost.svelte';
  import ChatAttachmentList from './ai/ChatAttachmentList.svelte';
  import EmptyStateTip from './assist/EmptyStateTip.svelte';
  import CountMark from './marks/CountMark.svelte';
  import PostMarker from './posts/PostMarker.svelte';
  import AgentCarousel from './surfaces/AgentCarousel.svelte';
  import SurfaceStrip from './surfaces/SurfaceStrip.svelte';
  import BlockKeyHints from './terminal/BlockKeyHints.svelte';
  import { createAgentBlocks } from './terminal/agent-blocks.svelte';
  import { createBlockKeys } from './terminal/block-keys.svelte';
  import { createCenterSpec } from './terminal/center-spec.svelte';
  import { createCommandLaunch } from './terminal/command-launch.svelte';
  import { createConsoleList } from './terminal/console-list.svelte';
  import { createConsoleMoves } from './terminal/console-moves.svelte';
  import { createFileDrop } from './terminal/file-drop.svelte';
  import { createFollowEnd, MAIN } from './terminal/follow-end.svelte';
  import { createFullScreen, type FullScreen } from './terminal/full-screen.svelte';
  import { createOutputCopy } from './terminal/output-copy';
  import { createPaneSizes } from './terminal/pane-sizes.svelte';
  import type { PtyRequestEvent } from './terminal/pty-command';
  import { browseDatabase, connectWorkspace, connectWsl, doctorHostOf, openBrowser, transferFiles, viewFile } from './terminal/session-commands';
  import { createTerminalView } from './terminal/terminal-view.svelte';

  interface Props {
    /**
     * The desktop this Terminal belongs to. When set, the execution list is
     * scoped to THIS desktop's foreground process (desktopStore.executionsForDesktop),
     * so switching to another desktop does not swap this Terminal's keyed
     * {#each} list and destroy its live PTY blocks. Falls back to the global
     * active-desktop executions when omitted.
     */
    desktopId?: string;
    /** Callback when a PTY command (/x, /claude, /edit) requests PTY mode */
    onPtyRequest?: (event: PtyRequestEvent) => void;
    /** Opens the file viewer for /view. `ownerProcessId`: the process it was typed in; absent, the one in front. */
    onViewRequest?: (filePath: string, ownerProcessId?: string) => void;
    /**
     * Callback when /db opens the database browser: an absolute host path, its session, and the
     * desktop process holding that session (the binding that survives a reconnect).
     */
    onDatabaseRequest?: (path: string, sessionManagerId: string | null, ownerProcessId: string | null) => void;
    /** This desktop's overlay: the live shelf lists its agent chats that are busy out of sight. */
    overlay?: DesktopOverlayState;
    /** True while an editor, viewer or chat covers this terminal (its layer is `visibility: hidden`). */
    layerHidden?: boolean;
  }

  let { desktopId, onPtyRequest, onViewRequest, onDatabaseRequest, overlay, layerHidden = false }: Props = $props();

  // Connection doctor state
  let doctorHost = $state<string | null>(null);

  // What this view is made of, each part beside what changes with it (./terminal). Made in this order: their effects run in it.
  const term = createTerminalView({
    get desktopId() { return desktopId; },
    get overlay() { return overlay; },
    get layerHidden() { return layerHidden; }
  });
  const commands = createCommandLaunch({ onPtyRequest: (event) => onPtyRequest?.(event), focusInput });
  const rows = createConsoleList(term);
  const panes = createPaneSizes(term);
  const center = createCenterSpec(term, () => screen.fullscreenExecutionId);
  const blockKeys = createBlockKeys({ output: () => term.outputContainer, focusInput, openMoveMenu });
  const screen: FullScreen = createFullScreen(term, { cardFocused: (id) => { rows.lastFocusedCard = id; } });
  const moves = createConsoleMoves(term, rows, { focusedTerminal: () => screen.focusedPtyExecutionId });
  const agents = createAgentBlocks(term, screen, blockKeys.blockHeaders);
  const follow = createFollowEnd(term, agents);
  const fileDrop = createFileDrop(term, panes, screen, focusInput);
  const outputCopy = createOutputCopy(() => term.outputContainer);

  /**
   * Parse and execute session management slash commands.
   * Returns true if the command was handled, false otherwise.
   */
  function executeSessionCommand(command: string, target: ExecutionTarget | null): boolean {
    const trimmed = command.trim();
    const parts = trimmed.split(/\s+/);
    const cmd = parts[0]?.toLowerCase();
    const rest = parts.slice(1).join(' ').trim();
    const line = { command, trimmed, cmd, rest, target };

    switch (cmd) {
      case '/help': desktopStore.addCommandInfo(command, slashHelpText()); return true;
      case '/browser': openBrowser(line); return true;
      case '/wsl': connectWsl(line); return true;
      case '/workspace': connectWorkspace(line); return true;
      case '/doctor': doctorHost = doctorHostOf(line) ?? doctorHost; return true;
      case '/report': reportDialog.show(); return true;
      case '/feedback': feedbackDialog.show(trimmed.slice(cmd.length).trim()); return true;
      case '/view': viewFile(line, onViewRequest); return true;
      case '/db': browseDatabase(line, onDatabaseRequest); return true;
      case '/download':
      case '/upload':
      case '/sync': return transferFiles(line);
      default: return false;
    }
  }

  /**
   * Main command handler. Dispatches through a clear pipeline:
   * 1. PTY slash commands (/x, /claude, /edit, /ssh, /docker)
   * 2. Session management (/wsl, /workspace, /browser, /doctor, etc.)
   * 3. Unknown slash commands (/foo) — report a clear error, don't leak to PowerShell
   * 4. Everything else goes to the caller's `sm:exec`, which asks the backend to route it
   *    (`routePty`, with {@link ptyRouteFor} spawning a command that needs a terminal)
   *
   * `target` is the tab the command was typed into, captured by the caller at the keypress.
   */
  async function handleCommandExecute(
    command: string,
    target: ExecutionTarget | null = desktopStore.captureExecutionTarget()
  ): Promise<boolean> {
    const notReady = runsAtPrompt(command) ? placeNotReady(target) : null;
    if (notReady) {
      desktopStore.addCommandError(command, notReady, target ?? undefined);
      return true;
    }

    if (commands.handlePtySlashCommand(command, target)) return true;

    if (executeSessionCommand(command, target)) return true;

    // A slash-shaped token (/ai) that no dispatcher claimed is a mistyped
    // command, not a shell command. Report it clearly instead of forwarding
    // "/ai" to PowerShell, which produces a confusing "not recognized" error.
    const unknown = classifyUnknownSlashCommand(command);
    if (unknown) {
      const hint = unknown.suggestions.length
        ? `Did you mean ${unknown.suggestions.join(', ')}?`
        : 'Type / to see available commands.';
      desktopStore.addCommandError(command, `Unknown command: ${unknown.name}. ${hint}`);
      return true;
    }

    return false;
  }

  /**
   * The start page (docs/features/start-page.md): this desktop's terminal on this computer is ready and nothing has been
   * run in it. Not after a `clear`, which asks for an empty screen, and not for another computer's: what is found is here.
   */
  let startPageRef = $state<{ enter: () => boolean }>();
  const startPageShown = $derived.by(() => {
    if (!desktopId || desktopStore.clearedCommandsForDesktop(desktopId).length > 0) return false;
    const front = desktopStore.desktops.find((d) => d.id === desktopId);
    const process = front?.processes.find((p) => p.id === front.foregroundProcessId);
    if (process && restoreResults.isReading(process.id)) return false;
    const smId = process && cliOf(front)?.id === process.id ? consoleStore.sessionManagerOf(consoleStore.targetOf(process), process) : process?.sessionManagerId;
    const session = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    return session?.state === 'connected' && session.connectionKind === 'local';
  });

  let consoleHeader = $state<{ focusNeedsYou: () => boolean } | undefined>(undefined);
  let paneCorner = $state<{ focusCorner: () => boolean; openLiveList: () => void; focusLiveList: () => boolean } | undefined>(undefined);

  /** Ctrl+Alt+M: the move menu for the focused inline terminal, else the CLI's newest live one. */
  export function openMoveMenu(executionId?: string): boolean {
    return moves.openMoveMenu(executionId);
  }

  /** The keyboard to the pane beside the focused one, by arrow key name (`ArrowLeft`…), for the leader's arrows (App.svelte). */
  export function movePaneFocusToward(arrowKey: string): boolean {
    return panes.movePaneFocusToward(arrowKey);
  }

  /** Enter the history: its last block. */
  export function focusLastBlock(): boolean {
    return blockKeys.focusLastBlock();
  }

  // Expose focusInput method for external callers (e.g., when closing overlays)
  export function focusInput() {
    commandInputRef?.focus();
  }

  /**
   * The user asked for the command input (Ctrl+Shift+Tab out of a terminal, Ctrl+/). It belongs to a console, and is
   * hidden while a program's pane is in front, so that desktop's console pane comes to the front first.
   */
  export function goToCommandInput() {
    const processes = term.desktopForSplit?.processes ?? [];
    const isConsole = (id: string | null | undefined) => frontKindOf(processes.find((p) => p.id === id)) === 'session';
    const consolePane = isConsole(term.foregroundId) ? undefined : term.paneIds.find(isConsole);
    if (!consolePane) { focusInput(); return; }
    term.focusPane(consolePane);
    // The input is disabled until its console is in front: the focus owner keeps trying until it can take the keyboard.
    centerFocus.request(desktopId ?? desktopStore.activeDesktopId, { input: true });
  }

  /** The live terminal block in front (its execution), or null: the prompt, a chat or a page is. */
  export function frontTerminal(): string | null {
    return center.centerSpec.kind === 'xterm' ? center.centerSpec.executionId : null;
  }

  /**
   * Put the keyboard in this desktop's foreground process — whatever kind it is — once it is
   * mounted and on screen. The way back to the work from anywhere (rail, dock, an overlay closing).
   */
  export function focusForeground() {
    centerFocus.request(desktopId ?? desktopStore.activeDesktopId);
  }

  /** The keyboard goes back from the header or the corner: to the entry, or to what covers it (a full-screen terminal). */
  function leaveToWork() {
    if (screen.inputHiddenNow) focusForeground();
    else focusInput();
  }

  // Focus input when clicking empty space in the terminal
  function handleTerminalClick(event: MouseEvent) {
    const target = event.target as HTMLElement;
    // Don't steal focus from interactive elements, xterm terminals, text
    // selections, or anything explicitly focusable (e.g. object-navigator tree
    // rows carry a tabindex so keyboard navigation can keep focus on them).
    // A chat's pane is the chat's own: a click in it is never a click on empty terminal space.
    if (target.closest('button, a, input, textarea, select, [contenteditable], [tabindex], .inline-pty, .agent-host')) return;
    if (window.getSelection()?.toString()) return;
    commandInputRef?.focus();
  }

  // Export the execute handler via context so CommandInput can use it
  setContext('terminal-execute-handler', handleCommandExecute);
  setContext('terminal-pty-route', ptyRouteFor);

  let commandInputRef: { focus: () => void; runLine: (line: string, enhance: EnhanceKey | null) => void } | undefined;

  /**
   * A finished (or cut-off) block's Rerun: its line goes through the command bar as if typed and submitted, so it is routed,
   * recorded in history and run exactly as Enter would. A CLI row from another machine names that machine (`@host`).
   * It runs what the block ran: its enhanced view again, or the standard command, whatever Enter does by now.
   */
  function rerunBlock(execution: Execution, enhance: EnhanceKey | null = execution.enhanced ? 'enhanced' : null) {
    const home = rows.cliMachinesShown.find((m) => m.home)?.hostKey;
    const other = rows.cliPlan && execution.hostKey && execution.hostKey !== home
      ? rows.cliMachinesShown.find((m) => m.hostKey === execution.hostKey)?.label ?? null
      : null;
    const machine = other ? (/\s/.test(other) ? `"${other}"` : other) : null;
    commandInputRef?.runLine(machine ? `@${machine} ${execution.command}` : execution.command, enhance);
  }

  /**
   * The queue line's Stop all / Dismiss all, for the process the spinner speaks for (the active
   * desktop's foreground — the same one `isExecuting` reads). Stop asks the server for every
   * running and queued command; whatever it does not settle in time becomes dismissable here.
   */
  const queueControl = $derived.by(() => {
    const fg = desktopStore.activeForegroundProcess;
    if (!fg) return null;
    const { executions, orphanIds } = desktopStore.queuedExecutions(fg.id);
    return queueStopControl(executions, orphanIds.length);
  });

  function stopQueue() {
    const fg = desktopStore.activeForegroundProcess;
    if (fg) desktopStore.stopAllExecutions(fg.id);
  }

  // Handle backgrounding the current execution
  function backgroundCurrentExecution() {
    const current = desktopStore.currentExecution;
    if (!current) return;
    desktopStore.markBackgrounded(current.id);
  }

  /**
   * The leader's Zoom, tmux's prefix z: with panes on screen the focused pane fills the view (again
   * to restore); otherwise the live terminal block in front goes fullscreen, or back. False when
   * there is nothing to zoom.
   */
  export function toggleZoom(): boolean {
    if (desktopId && term.foregroundId && term.splitActive) {
      desktopStore.togglePaneZoom(desktopId, term.foregroundId);
      return true;
    }
    if (screen.fullscreenExecutionId !== null) {
      screen.toggleFullscreen(screen.fullscreenExecutionId);
      return true;
    }
    const spec = center.centerSpec;
    if (spec.kind === 'xterm' && spec.executionId) {
      screen.toggleFullscreen(spec.executionId);
      return true;
    }
    return false;
  }

  // Debounced spinner: only show after 300ms to avoid flashing for fast commands
  let showSpinner = $state(false);
  let spinnerTimer: ReturnType<typeof setTimeout> | null = null;
  $effect(() => {
    const executing = desktopStore.isExecuting;
    if (executing) {
      spinnerTimer = setTimeout(() => { flushSync(() => { showSpinner = true; }); }, 300);
    } else {
      if (spinnerTimer) { clearTimeout(spinnerTimer); spinnerTimer = null; }
      showSpinner = false;
    }
    return () => { if (spinnerTimer) { clearTimeout(spinnerTimer); spinnerTimer = null; } };
  });

  let mainShelf: { jumpFirst: () => boolean } | undefined = $state();
  const paneShelves: Record<string, { jumpFirst: () => boolean }> = $state({});
  /** What the console in front runs: its header's needs-you buttons and its live list read it. */
  const consoleLive = $derived<ConsoleLive | null>(term.cliInFront && !term.splitActive ? {
    live: rows.cliLive, moved: moves.cliMoved, waiting: rows.waitingRows, machines: rows.cliMachinesShown, liveSessionOf: term.liveSessionOf, onGoTo: moves.showMoved,
    onBringBack: moves.bringBack,
    onStop: (executionId) => desktopStore.stopExecution(executionId)
  } : null);

  /** The console's running work, by where it is (the header count's list). False without a console, or with nothing running. */
  export function openLiveList(): boolean {
    return term.cliInFront && !term.splitActive ? paneCorner?.focusLiveList() ?? false : false;
  }

  /** Jump to the first stub of the focused pane's shelf (Ctrl+Alt+L). False when it is empty. */
  export function jumpToLive(): boolean {
    // With the CLI in front, Ctrl+Alt+L focuses the pane's corner (it carries what the live strip did that has no
    // other home: needs-you items, the undo offer, the live list).
    if (term.cliInFront && !term.splitActive) {
      const went = consoleHeader?.focusNeedsYou() || (paneCorner?.focusCorner() ?? false);
      // Both lie under a full-screen terminal, and so does what they go to.
      if (went && screen.fullscreenExecutionId !== null) screen.toggleFullscreen(screen.fullscreenExecutionId);
      return went;
    }
    if (!term.shelfActive) return false;
    const shelf = term.splitActive && term.foregroundId ? paneShelves[term.foregroundId] : mainShelf;
    return shelf?.jumpFirst() ?? false;
  }

  function handleKeyDown(event: KeyboardEvent) {
    // Every mounted desktop's Terminal shares this window-level keydown listener (desktops are
    // CSS-hidden, not unmounted). Only the active desktop's terminal must react — otherwise
    // Ctrl+H/Ctrl+L/Ctrl+C fire once per open desktop (e.g. 3 desktops → 3 agent chats).
    if (desktopId && desktopId !== desktopStore.activeDesktopId) return;

    // Alt+Arrow walks the live panes: from inside one (a terminal included — terminal-focus.ts
    // gives it up there), from the command input, or with nothing focused. It takes the place of
    // Alt+Up's step into the history while a pane layout is shown.
    if (term.splitActive && isPaneNavChord(event)) {
      const t = event.target as HTMLElement | null;
      const fromInput = !t || t === document.body || t.classList?.contains('input');
      if ((fromInput || inPaneLayout(event)) && panes.movePaneFocus(event)) {
        event.preventDefault();
        return;
      }
    }

    // Ctrl+C, Ctrl+L and Ctrl+H below are the three a terminal needs most — interrupt, clear, and
    // a plain control code. While a terminal has focus they are its input, not app shortcuts.
    if (shouldYieldToTerminal(event)) return;

    // Alt+Up: step out of the input and into the history. Only from the command input (or
    // with nothing focused) — a focused table or editor owns Alt+Up for itself.
    if (event.altKey && !event.ctrlKey && !event.shiftKey && !event.metaKey && event.key === 'ArrowUp') {
      const t = event.target as HTMLElement | null;
      const fromInput = !t || t === document.body || t.classList?.contains('input');
      if (fromInput && focusLastBlock()) event.preventDefault();
    }

    // Ctrl+C to cancel current execution
    if (event.ctrlKey && event.key === 'c' && desktopStore.cancel()) {
      event.preventDefault();
    }

    // Ctrl+L to clear terminal output
    // Not with Alt: Ctrl+Alt+L is the live shelf's jump, which must never clear the history.
    if (event.ctrlKey && !event.altKey && event.key === 'l') {
      event.preventDefault();
      // clear() removes finished output for good and ends nothing: a running command stays, a live inline terminal
      // goes to the dock, and the commands stay in the history (utils/console-clear.ts). The same path `cls` takes.
      desktopStore.clear();
    }

    // Ctrl+H - Quick agent help (an /acp chat naming no agent: the host starts BEAGLE_ACP_COMMAND, else this
    // project's last agent, else its default) with current command input as context
    if (event.ctrlKey && event.key === 'h') {
      event.preventDefault();
      const currentInput = desktopStore.inputBuffer;
      const prompt = currentInput.trim()
        ? `Help me with this PowerShell command: ${currentInput}`
        : undefined;
      commands.launchPty({ type: 'acp', args: [], initialPrompt: prompt, label: 'Agent Help' });
    }
  }

  onMount(() => {
    window.addEventListener('keydown', handleKeyDown);
    document.addEventListener('selectionchange', outputCopy.markSelectedTerminals);
    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      document.removeEventListener('selectionchange', outputCopy.markSelectedTerminals);
    };
  });
</script>

<svelte:window
  onpointerdowncapture={() => { term.pressFocus = { focus: term.foregroundId, inputHidden: screen.inputHiddenNow }; }}
  onpointerupcapture={() => setTimeout(panes.releasePress)}
  onpointercancelcapture={panes.releasePress}
  onblur={panes.releasePress}
/>

    <!-- A pane's header, herdr desktop's way: its name, and on hover or focus its layout buttons.
         It is the pane's handle: dragged, it goes onto another pane, the dock or a desktop
         (process-drag.svelte.ts) — never the body, where a drag selects text. A shell pane's blocks
         carry no placement controls of their own (a tile's, a chat's and a page's headers do), so
         its splits are here; `lone` is the header of a shell shown alone, which has no zoom. -->
    <!-- At the end of a pane's title: what its programs ask (opens it in the window's panel), and the messages its agents
         have not read (every view's mark: CountMark). -->
    {#snippet mailMark(processId: string)}
      {@const process = term.processById.get(processId)}
      {@const owners = process ? terminalIdsOf(process) : []}
      {@const unread = processMessages.unread(owners)}
      <PostMarker {owners} inTitle />
      <CountMark kind="message" size="small" count={unread} label={unreadWords(unread)}
        onopen={(el) => openMessages(owners, process?.name ?? 'this terminal', el)} />
    {/snippet}
    {#snippet paneHeader(processId: string, focused: boolean, lone: boolean)}
      {@const h = panes.paneHeaderOf(processId)}
      {@const paneProcess = term.processById.get(processId)}
      <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
      <div class="pane-title tile-row pane-reveal-host" class:focused class:lone class:needs={h?.state.tone === 'needs'}
        data-testid={lone ? 'lone-pane-title' : 'pane-title'}
        data-process-id={processId}
        role="group" tabindex="-1" aria-label={h?.label ?? ''}
        onpointerdown={(e) => { if (desktopId) processDrag.press(e, desktopId, processId, { el: e.currentTarget as HTMLElement }); }}
        >{#if h}<TileHeader title={h.title} nameTitle={`${h.name} · drag to a pane, the dock or another desktop`} headerState={h.state}
          glyph={h.glyph} console={h.console} place={h.place} machine={h.machine} {desktopId} ownerProcessId={processId}
          cwdTestId="pane-cwd" mail={paneMail} hover={paneHover} trailing={paneTrailing} keepButtons
          flow={paneProcess ? processRingFlow(paneProcess, h.state.orb === 'working' ? 'working' : 'ready') : undefined} />{/if}</div>
      {#snippet paneMail()}{@render mailMark(processId)}{/snippet}
      {#snippet paneHover()}
        {#if desktopId && term.splitsFromTitle(processId)}
          <PaneSplitButtons {desktopId} {processId} testIdPrefix="pane-title"
            zoom={lone ? undefined : { zoomed: term.paneLayout?.zoomed === processId, toggle: () => desktopStore.togglePaneZoom(desktopId!, processId) }} />
        {/if}
      {/snippet}
      {#snippet paneTrailing()}
        <!-- A page drawn small is a glance (its page parked): its own bar, with the ✕, is not on
             screen, so the title carries the one Close (process-close.ts). -->
        {#if desktopId && !lone && (term.isBrowser(processId) || term.isViewer(processId)) && panes.modeOf(processId) !== 'live'}
          <PaneCloseButton {desktopId} {processId} />
        {/if}
      {/snippet}
    {/snippet}

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="terminal"
  bind:this={term.terminalEl}
  data-center-root={desktopId ?? ''}
  class:input-top={settingsStore.inputPosition === 'top'}
  onclick={handleTerminalClick}
  ondragenter={fileDrop.handleDragEnter}
  ondragover={fileDrop.handleDragOver}
  ondragleave={fileDrop.handleDragLeave}
  ondrop={fileDrop.handleDrop}
>
  {#if !term.splitActive && desktopId && term.foregroundId && term.splitsFromTitle(term.foregroundId) && !term.agentInFront && !term.browserInFront && !term.viewerInFront && !term.panelInFront}
    {@render paneHeader(term.foregroundId, true, true)}
  {/if}
  {#if !term.splitActive}
    {#if agents.agentBlocks.has('main')}
      <AgentCarousel owners={term.surfaceOwnersOf(term.foregroundId, 'main')} {desktopId} />
    {:else}
      <SurfaceStrip processId={term.foregroundId} owners={term.surfaceOwnersOf(term.foregroundId, 'main')} panels={false} />
    {/if}
  {/if}
  <!-- The pane as a tab group (model pane-tabs): its CLI, everything from here to the end of the output, and the
       panels its program opened. Split, each pane is its own group (below) and this one only draws its CLI. -->
  <PaneTabs {desktopId} {overlay} hostId={term.splitActive || term.panelInFront ? null : term.foregroundId} owners={term.surfaceOwnersOf(term.foregroundId, 'main')}
    enabled={!term.splitActive && !term.panelInFront}>
  {#if !term.splitActive}
    {#if !term.cliInFront}
    <LiveShelf bind:this={mainShelf} rendered={term.renderedExecutions} pane="main" paneProcessId={term.foregroundId}
      foregroundProcessId={term.foregroundId} scroller={() => term.outputContainer} liveSessionOf={term.liveSessionOf} {overlay}
      active={term.shelfActive} onHeightChange={(h) => follow.shelfChanged(MAIN, h)} focusFallback={focusInput} />
    {/if}
  {/if}
  {#if consoleLive && term.cliRow}
    <ConsoleHeader bind:this={consoleHeader} machines={rows.cliMachinesShown} target={consoleStore.targetOf(term.cliRow)} cli={consoleLive} onLeave={leaveToWork}
      liveOnly={rows.liveOnly} finishedHidden={term.renderedExecutions.filter((r) => !r.parked && r.execution.endTime).length}
      olderDaemon={consoleStore.isUnsupported(term.cliRow.id)}
      onToggleFilter={() => (rows.liveOnly = !rows.liveOnly)} onOpenLiveList={() => paneCorner?.openLiveList()}
      onStopAll={() => { if (term.foregroundId && confirm('Stop everything running in this console?')) desktopStore.stopAllExecutions(term.foregroundId); }} />
  {/if}
  {#if moves.moveMenu}
    <div use:portal data-testid="move-menu">
      <ContextMenu items={moves.moveItems} x={moves.moveMenu.x} y={moves.moveMenu.y} label="Move to" onClose={() => (moves.moveMenu = null)} />
    </div>
  {/if}
  {#if term.endedForeground}
    <EndedProcessBar process={term.endedForeground.process} action={term.endedForeground.action} resume={term.endedForeground.resume} />
  {/if}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="output-container"
    class:split={term.splitActive}
    class:agent={term.agentInFront || term.browserInFront || term.viewerInFront || term.panelInFront}
    class:stretched={!term.splitActive && agents.paneStretched('main')}
    style:--shelf-took="{follow.shelfTook[MAIN] ?? 0}px"
    bind:this={term.outputContainer}
    bind:clientHeight={rows.listViewHeight}
    use:follow.followEnd={MAIN}
    oncopy={outputCopy.handleOutputCopy}
    onkeydown={blockKeys.handleBlockKeyDown}
    onfocusin={(e) => { blockKeys.blockCursorActive = !!(e.target as HTMLElement).matches?.('[data-block-header]'); }}
    onfocusout={() => { blockKeys.blockCursorActive = false; }}
  >
    <!-- Floating, never a row: the output's last line sits directly on the command bar (PaneCorner). -->
    <PaneCorner bind:this={paneCorner} entryAtTop={settingsStore.inputPosition === 'top'} viewHeight={rows.listViewHeight}
      scroller={() => term.outputContainer} onLeave={leaveToWork}
      cli={consoleLive} />
    <!-- What stands in for the pane's content, at the list's far end from the entry: never between the output and the bar. -->
    {#snippet paneNotices()}
      {@const sendingTo = term.sendingTo}
      {@const setupFailure = term.setupFailure}
      {#if sendingTo}
        <FirstInstallCard host={sendingTo.label} progress={connectionStore.getConnectionState(sendingTo.key)?.stageMessage}
          onPlain={connectionStore.canStopInstall(sendingTo.key) ? () => void plainInstead(sendingTo.key, sendingTo.label) : undefined} />
      {:else if setupFailure?.setup && isFirstInstall(setupFailure.setup)}
        {@const p = term.processById.get(setupFailure.processId)}
        {@const key = p ? processConnectionKey(p) : undefined}
        <FirstInstallCard host={key ? hostLabelOf(key) : (setupFailure.host ?? 'The host')} setup={setupFailure.setup}
          onSend={() => key && void sendHelper(key, hostLabelOf(key), () => restoreStatus.retryConnect(setupFailure.processId, true))}
          onPlain={() => key && void plainInstead(key, hostLabelOf(key))} />
      {:else if setupFailure?.setup}
        <!-- A host that needs setup before it connects: the pane's content until it does (the bar is tinted meanwhile). -->
        <HostSetupCard
          setup={setupFailure.setup}
          host={setupFailure.host ?? term.processById.get(setupFailure.processId)?.name ?? 'The host'}
          onRetry={() => restoreStatus.retryConnect(setupFailure.processId, true)}
        />
      {/if}
      {#if term.frontSessionProcess?.sessionId}
        <PaneInterruptionMarker
          sessionId={term.frontSessionProcess.sessionId}
          sessionManagerId={term.frontSessionProcess.sessionManagerId}
        />
      {/if}
    {/snippet}
    {#if !rows.listAtTop}{@render paneNotices()}{/if}
    {#snippet earlierFold(count: number)}
      <button type="button" class="earlier-fold" data-testid="earlier-fold" onclick={() => (rows.earlierOpen = true)}>
        ▸ {count} earlier command{count === 1 ? '' : 's'}
      </button>
    {/snippet}
    {#snippet execSlot(execution: Execution, parked: boolean, fillsPane = false, ownerId = '')}
      {@const tile = desktopId && term.processById.get(ownerId)?.type === 'pty' ? ownerId : null}
      <!-- An inline terminal (started at a shell's prompt) gets the same controls, done to the block:
           it is the terminal the user is looking at, whatever process's transcript holds it. -->
      {@const inline = !tile && desktopId && ownerId && execution.outputs.some((o) => o.type === 'pty')
        && desktopStore.getLiveInlinePtySession(execution.id) ? ownerId : null}
      <!-- Its × also when the page holds no live binding yet (a restored block not on screen since):
           the block still runs its terminal, and the × is how it is ended (inlinePtyProcessOf). -->
      {@const closeable = inline ?? (!tile && desktopId && ownerId && inlinePtyProcessOf(desktopStore, execution) ? ownerId : null)}
      <div class="exec-slot" class:parked class:lifting={moves.liftingExecution === execution.id} use:observeVisibility={{ id: execution.id, parked }} use:follow.followBlock={{ shown: !parked, pin: !rows.listAtTop }}>
      {#if moves.liftingExecution === execution.id}
        <div class="lift-label" data-testid="lift-label">Release here or press Esc to leave it</div>
        {#if inputMode.touch && desktopId}
          <ConsoleDropBar {desktopId} applies={moves.barApplies} onDrop={moves.dropOnBar} placement="inline" />
        {/if}
      {/if}
      <ExecutionBlock
        {execution}
        {fillsPane}
        stretched={!fillsPane && !parked && screen.fullscreenExecutionId === null && agents.agentBlockByExecution.get(execution.id)?.stretched === true}
        onToggleStretch={!fillsPane && agents.agentBlockByExecution.has(execution.id) ? () => agents.toggleStretch(execution.id) : undefined}
        onShowEarlier={agents.agentBlockByExecution.get(execution.id)?.hasEarlier || follow.coveringOf(execution.id) ? () => agents.showEarlier(execution.id) : undefined}
        firstRowShown={follow.coveringOf(execution.id)?.cut === false}
        isFullscreen={screen.fullscreenExecutionId === execution.id}
        hiddenAttention={screen.fullscreenExecutionId === execution.id ? agents.hiddenAttention : 0}
        refreshToken={screen.ptyRefreshToken}
        onToggleFullscreen={() => screen.toggleFullscreen(execution.id)}
        onPtyFocus={() => screen.handlePtyFocus(execution.id)}
        onPtyBlur={screen.handlePtyBlur}
        onPtySessionCreated={screen.handlePtySessionCreated}
        onPtySessionExited={screen.handlePtySessionExited}
        liveSessionId={desktopStore.getLiveInlinePtySession(execution.id)}
        onStop={() => desktopStore.stopExecution(execution.id)}
        onRerun={!tile && (execution.endTime || execution.cutOff) && execution.command.trim() && !execution.id.startsWith('system-') ? () => rerunBlock(execution) : undefined}
        onRunStandard={!tile && execution.enhanced && execution.endTime ? () => rerunBlock(execution, null) : undefined}
        onClear={!tile && ownerId && execution.endTime ? () => desktopStore.clearFinishedOutput(ownerId, execution.id) : undefined}
        onDock={() => moves.dockBlock(execution.id)}
        placementControls={tile ? tileControls : inline ? inlineControls : undefined}
        closeControl={tile ? tileClose : closeable ? inlineClose : undefined}
        headerHost={tile ?? null}
        besidePanels={!!tile && panes.besidePanels.has(tile)}
        endedControls={tile ? tileEnded : undefined}
        onHeaderDrag={tile && !execution.endTime ? (e, el) => processDrag.press(e, desktopId!, tile, { el }) : undefined}
        focused={!!tile && !parked && (term.splitActive ? ownerId === term.foregroundId : true)}
        homeHost={term.homeHost}
        inShell={!tile}
        headerTestId={tile && term.splitActive && !parked ? 'pane-title' : undefined}
        mail={tile ? tileMail : undefined}
        {desktopId}
        ownerProcessId={ownerId || null}
        autoCollapsed={!parked && !!rows.cliPlan?.collapsed.has(execution.id)}
        onUserToggle={rows.cliPlan ? (open) => { if (open) rows.userOpenedRows.add(execution.id); else rows.userOpenedRows.delete(execution.id); } : undefined}
        rowMachine={rows.cliPlan && !parked ? rows.machineLabelFor(execution) : null}
        lastLine={rows.cliPlan && execution.endTime ? lastLineOf(execution) : ''}
        failureTail={rows.cliPlan ? failureTailOf(execution) : []}
        capLines={rows.cliPlan && !parked && rows.cliLive.length > 1 ? (rows.listAtTop ? 6 : 12) : 0}
        needsYou={!!rows.cliPlan && processActivity.get(term.liveSessionOf(execution.id))?.state === 'needs-input'}
        cardSize={!parked && rows.cliPlan ? rows.cardSizeOf(execution.id) : null}
        onCardUserSized={() => rows.userSizedCards.add(execution.id)}
      />
      {#snippet tileMail()}{@render mailMark(tile!)}{/snippet}
      {#snippet tileEnded()}
        <!-- An exited tile's header: Resume its conversation, or Dismiss it — nothing to drag. -->
        <EndedTileActions desktopId={desktopId!} processId={tile!} />
      {/snippet}
      {#snippet tileControls(extra: ContextMenuItem[])}
        <!-- A terminal tile is a desktop process like a chat or a browser panel: the same Move /
             Dock controls (pane-actions.ts), docked or not — a docked terminal's view had none, so
             it could neither be moved nor put back from where it was. Split right / down open a new
             terminal in the new half; there is no "Show beside what is in front" (noSplit): a
             terminal's place is the main panel, and "Into the main panel" is the way back there when
             a shell on its session can hold it (inline-pty-dock.ts mergeTile). -->
        <!-- Its header is the pane's one header: the messages mark is after its name (mail), and its own acts are
             first in this ⋯ (extra), so the header has one ⋯. -->
        <PaneControls desktopId={desktopId!} processId={tile!} noSplit recede extraItems={extra}
          merge={desktopStore.canMergeTerminal(desktopId!, tile!) ? () => moves.mergeTile(tile!) : undefined} />
      {/snippet}
      {#snippet tileClose()}
        <!-- The tile's ×: the rail's Close, the same act (process-close.ts). -->
        <!-- Beside its peeled panel the command moves as the panel does: Move, then ×. -->
        {#if panes.besidePanels.has(tile!)}<TileMoveButton processId={tile!} />{/if}
        <PaneCloseButton desktopId={desktopId!} processId={tile!} close={panes.tileCloseAct(tile!)} />
      {/snippet}
      {#snippet inlineClose()}
        <!-- A running block's ×: docks its terminal, still running (process-close.ts). -->
        <PaneCloseButton desktopId={desktopId!} processId={closeable!}
          close={closeTerminalBlockAct(execution.id, execution.command, undefined, moves.dockRecorded)} />
      {/snippet}
      {#snippet inlineControls(extra: ContextMenuItem[])}
        <PaneControls desktopId={desktopId!} processId={inline!} recede
          extraItems={rows.cardSizeOf(execution.id)
            ? [{ label: 'Fill the console', testId: 'card-fill', action: () => rows.userSizedCards.add(execution.id) }, ...extra]
            : extra}
          inline={{
          dock: () => moves.dockBlock(execution.id),
          move: (to) => moves.moveBlock(execution.id, to),
          drag: { id: `block:${execution.id}`, label: execution.command, lift: () => moves.liftBlock(execution.id) }
        }} />
      {/snippet}
      </div>
    {/snippet}
    {#if term.splitActive}
      <div class="panes" class:dragging={panes.draggingBorder} data-testid="split-panes" data-pane-count={term.paneIds.length}
        data-pane-nav=""
        bind:this={term.panesEl} bind:clientWidth={panes.panesWidth} bind:clientHeight={panes.panesHeight}>
        <!-- One box per pane, absolutely placed from the layout, keyed by process: a split, a
             select-layout or a drag moves boxes and never remounts a running terminal. -->
        {#each term.paneIds as processId, i (processId)}
          {@const box = panes.paneBoxes.get(processId)}
          {@const list = term.paneLists.get(processId) ?? []}
          {@const fills = list.length === 1 && term.fillsPane(processId, list[0])}
          {@const mode = panes.modeOf(processId)}
          {@const paneState = panes.paneStates.get(processId)}
          <!-- The column takes the pointer, so a click on this pane's header or shelf focuses it too. -->
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <div class="pane-col" class:zoomed-out={!box} class:glance={mode !== 'live'} data-testid="layout-pane"
            data-process-id={processId} data-pane-mode={mode} data-pane-state={paneState ?? 'unknown'}
            style:left="{(box?.x ?? 0) * 100}%" style:top="{(box?.y ?? 0) * 100}%"
            style:width="{(box?.w ?? 0) * 100}%" style:height="{(box?.h ?? 0) * 100}%"
            onpointerdown={() => (mode === 'live' ? term.focusPane(processId) : term.focusGlance(processId))}
            onfocusin={() => (panes.paneWithFocus = processId)}
            onfocusout={(e) => { if (panes.paneWithFocus === processId && !(e.relatedTarget instanceof Node && (e.currentTarget as HTMLElement).contains(e.relatedTarget))) panes.paneWithFocus = null; }}
            data-asking={highlightsQuestion(paneState, panes.paneWithFocus === processId) ? '' : undefined}>
            {#if paneState}<StateRing state={paneState} still announce={false} seen={!highlightsQuestion(paneState, panes.paneWithFocus === processId)} />{/if}
            <!-- A terminal tile's block header IS the pane's header (one row, Decision 2): no title strip above it.
                 A live panel's bar (PanelHost) is too: its title, where it came from, Back, ×, and the drag. -->
            {#if !(mode === 'live' && ((list.length === 1 && term.processById.get(processId)?.type === 'pty') || term.isPanel(processId)))}{@render paneHeader(processId, processId === term.foregroundId, false)}{/if}
            {#if mode === 'live'}
              {#if agents.agentBlocks.has(processId)}
                <AgentCarousel owners={term.surfaceOwnersOf(processId, processId)} {desktopId} />
              {:else}
                <SurfaceStrip {processId} owners={term.surfaceOwnersOf(processId, processId)} panels={false} />
              {/if}
            {/if}
            <!-- This pane's tab group (model pane-tabs): its CLI below, and the panels its program opened. -->
            <PaneTabs {desktopId} {overlay} hostId={processId} owners={term.surfaceOwnersOf(processId, processId)}
              enabled={mode === 'live' && !term.isPanel(processId)}>
            <LiveShelf bind:this={paneShelves[processId]} rendered={term.renderedExecutions} pane={processId} paneProcessId={processId}
              foregroundProcessId={term.foregroundId} scroller={() => term.paneEls[processId]} liveSessionOf={term.liveSessionOf} {overlay}
              active={term.shelfActive && mode === 'live'} onHeightChange={(h) => follow.shelfChanged(processId, h)} focusFallback={focusInput} />
            <!-- A glance keeps the pane's blocks MOUNTED, hidden like a parked terminal: growing or
                 focusing it shows its terminal again with no re-attach, and while hidden its WebGL
                 context goes back to the page's budget (gpu-renderer.ts). -->
            {#if mode !== 'live'}
              {@const g = panes.glanceOf(processId)}
              <PaneGlance {mode} state={paneState} screenId={g.screenId} sessionManagerId={g.sessionManagerId} fallback={g.fallback} />
            {/if}
            <!-- svelte-ignore a11y_no_static_element_interactions -->
            <div class="pane" class:focused={processId === term.foregroundId} class:fill={fills} class:glanced={mode !== 'live'}
              class:stretched={!fills && agents.paneStretched(processId)}
              data-testid={panes.paneTestId(i)} style:--shelf-took="{follow.shelfTook[processId] ?? 0}px"
              bind:this={term.paneEls[processId]} use:follow.followEnd={processId}>
              {#if term.isAgent(processId)}<AgentHost {processId} {desktopId} {overlay} />{/if}
              {#if term.isBrowser(processId)}<BrowserHost {processId} {desktopId} />{/if}
              {#if term.isViewer(processId)}<ViewerHost {processId} />{/if}
              {#if term.isPanel(processId)}<PanelHost {processId} />{/if}
              {#if term.waitingProcess(processId)}<WaitingTile process={term.waitingProcess(processId)!} />{/if}
              {#each list as execution (execution.id)}{@render execSlot(execution, false, fills, processId)}{/each}
            </div>
            </PaneTabs>
          </div>
        {/each}
        <!-- A focusable separator is the ARIA window-splitter pattern. -->
        {#each panes.paneHandles as h (h.path.join('.') + ':' + h.index)}
          <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
          <div class="split-handle" class:horizontal={h.dir === 'v'} data-testid="split-handle" role="separator"
            aria-orientation={h.dir === 'h' ? 'vertical' : 'horizontal'}
            tabindex="0" aria-valuenow={Math.round(panes.borderAt(h) * 100)}
            style:left="{h.x * 100}%" style:top="{h.y * 100}%"
            style:width={h.dir === 'h' ? null : `${h.w * 100}%`} style:height={h.dir === 'h' ? `${h.h * 100}%` : null}
            title="Drag to size · double-click to let it follow focus again"
            onpointerdown={(e) => panes.startBorderDrag(e, h)}
            ondblclick={() => panes.unpinBorder(h)}
            onkeydown={(e) => panes.nudgeBorder(e, h)}></div>
        {/each}
        {#each term.parkedList as { execution, processId } (execution.id)}{@render execSlot(execution, true, false, processId)}{/each}
      </div>
    {:else}
      {#if term.agentInFront}<AgentHost processId={term.foregroundId!} {desktopId} {overlay} />{/if}
      {#if term.browserInFront}<BrowserHost processId={term.foregroundId!} {desktopId} />{/if}
      {#if term.viewerInFront}<ViewerHost processId={term.foregroundId!} />{/if}
      {#if term.waitingInFront}<WaitingTile process={term.waitingInFront} />{/if}
      {#if term.panelInFront}<PanelHost processId={term.foregroundId!} />{/if}
      {#if rows.cliPlan && rows.cliPlan.earlier.length > 0 && !rows.listAtTop}{@render earlierFold(rows.cliPlan.earlierCommands)}{/if}
      <!-- A terminal tile with panels beside it has the pane, as in a split: its tab is not a card in a transcript. -->
      {#each rows.cliRowsShown as { execution, parked, processId } (execution.id)}{@render execSlot(execution, parked,
        !parked && rows.cliRowsShown.length === 1 && !!desktopId && paneTabs.hasTabs(desktopId, processId) && term.fillsPane(processId, execution), processId)}{/each}
      {#if rows.cliPlan && rows.cliPlan.earlier.length > 0 && rows.listAtTop}{@render earlierFold(rows.cliPlan.earlierCommands)}{/if}
      {#if rows.listAtTop}{@render paneNotices()}{/if}
      {#if !term.agentInFront && !term.browserInFront && !term.viewerInFront && !term.panelInFront && !term.waitingInFront && term.renderedExecutions.length === 0}
        {#if startPageShown}
          <StartPage bind:this={startPageRef} onTake={(entry) => commandInputRef?.runLine(lineFor(entry), null)} onLeave={() => commandInputRef?.focus()} />
        {/if}
        {#if assistOn(assistTips)}<EmptyStateTip />{/if}
      {/if}
    {/if}

  </div>
  </PaneTabs>

  {#if blockKeys.blockCursorActive}<BlockKeyHints />{/if}

  {#if commands.acpPicker}
    {@const picking = commands.acpPicker}
    <AcpAgentPicker
      menu={picking.menu}
      onPick={commands.pickAcpAgent}
      onCancel={commands.closeAcpPicker}
    />
  {/if}

  {#if doctorHost}
    <ConnectionDoctor host={doctorHost} onClose={() => { doctorHost = null; }} />
  {/if}

  {#if fileDrop.showDropZone}
    <DropZone label={fileDrop.dropZoneLabel} />
  {/if}

  {#if moves.dragHere && desktopId && !(inputMode.touch && moves.liftingExecution)}
    <ConsoleDropBar {desktopId} applies={moves.barApplies} onDrop={moves.dropOnBar} placement={rows.listAtTop ? 'bottom' : 'top'} rect={moves.consoleRect} />
  {/if}
  {#if moves.backStub}
    <div class="drop-back-line" role="status" data-testid="drop-back-line">Back into this console</div>
  {/if}
  {#if moves.backOffer?.refused}
    <div class="drop-refused" role="status" data-testid="drop-refused">{moves.backOffer.refused}</div>
  {/if}

  <div class="command-input-slot" class:input-hidden={screen.inputHidden} data-input-hidden={screen.inputHidden || undefined}
    onpaste={fileDrop.consoleIntake.on.onpaste}>
    {#if fileDrop.consoleFiles}<ChatAttachmentList attachments={terminalFiles.of(fileDrop.consoleFiles)} />{/if}
    <CommandInput bind:this={commandInputRef} {desktopId} onEmptyTab={() => startPageRef?.enter() ?? false}
      busy={showSpinner ? { control: queueControl, onBackground: backgroundCurrentExecution, onStopQueue: stopQueue } : null} />
  </div>
</div>

<style>
  .earlier-fold {
    display: block;
    width: 100%;
    text-align: left;
    height: 24px;
    padding: 0 var(--spacing-md, 12px);
    background: transparent;
    border: 0;
    color: var(--fg-muted, #9aa0a6);
    font-size: 12px;
    cursor: pointer;
  }

  .terminal {
    position: relative;
    height: 100%;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-primary);
    min-height: 0;
    overflow: hidden;
  }

/* One block per slot. Transparent to layout; a parked one (a live terminal of a background tab) is kept mounted but unseen. */
  .exec-slot { display: contents; }
  .exec-slot.parked { display: none; }

  .output-container.split { display: flex; flex-direction: column; overflow: hidden; }
  /* A chat in front fills the area and scrolls itself; parked blocks beside it take no room. */
  .output-container.agent { display: flex; flex-direction: column; overflow: hidden; }
  .pane:has(> :global(.agent-host)), .pane:has(> :global(.browser-host)), .pane:has(> :global(.viewer-host)) { display: flex; flex-direction: column; overflow: hidden; }
  /* The layout's boxes are placed absolutely from pane-layout.ts's rects; each pane column is a
     flex column (title, strip, shelf, scroller) whose scroller takes the rest down to the box's
     bottom edge exactly. */
  .panes { flex: 1; position: relative; min-height: 0; }
  .pane-col { position: absolute; box-sizing: border-box; padding: 3px; display: flex; flex-direction: column; min-width: 0; min-height: 0; }
  .pane-col.zoomed-out { display: none; }
  /* Sizes follow focus and state: a box glides to its new size, except under the pointer. */
  .pane-col, .split-handle { transition: left 0.22s ease, top 0.22s ease, width 0.22s ease, height 0.22s ease; }
  .panes.dragging .pane-col, .panes.dragging .split-handle { transition: none; }
  @media (prefers-reduced-motion: reduce) {
    .pane-col, .split-handle { transition: none; }
  }
  .pane-col.glance { cursor: pointer; }
  /* Hidden, never unmounted: the pane's terminal stays attached while its glance is shown. */
  .pane.glanced { display: none; }
  /* A pane's own header is a tile row (global.css `.tile-row`, TileHeader inside): the pane's drag handle. */
  .pane-title { flex: 0 0 auto; cursor: grab; touch-action: none; }
  .pane-title.lone { border-bottom: 1px solid var(--border-color); }
  .split-handle { position: absolute; z-index: 2; width: 6px; margin-left: -3px; cursor: col-resize; background: var(--border-color, #444); border-radius: 3px; opacity: 0; }
  .split-handle.horizontal { width: auto; height: 6px; margin-left: 0; margin-top: -3px; cursor: row-resize; }
  .split-handle:hover, .split-handle:focus-visible { opacity: 0.8; }
  /* scrollbar-gutter: the scroller's width must not change when its scrollbar appears. A block sizes
     its terminal to the width it sees; when the output then grew past the pane the scrollbar took
     that width back, and every finished block stuck out sideways (nested scrollbars on a long git pull). */
  .pane { flex: 1 1 0; min-width: 0; min-height: 0; overflow-y: auto; scrollbar-gutter: stable; border: 1px solid transparent; border-radius: 4px; padding: 0 var(--view-pad); --view-pad: var(--spacing-xs); }
  /* Focus is not state (Decision 2): a neutral border, never the accent green or the needs-you amber. */
  .pane.focused { border-color: var(--border-focus); box-shadow: 0 0 0 0.5px var(--border-focus); }
  /* A terminal tile's pane: its block is drawn full size inside it (ExecutionBlock fillsPane). */
  .pane.fill { position: relative; overflow: hidden; padding: 0; }
  /* The agent detail view: the pane's agent terminal is drawn to every edge of what the carousel leaves
     (ExecutionBlock stretched: in the flow, exactly one view tall). The pane keeps scrolling: the rest of the
     transcript is above and below the terminal, never under it. */
  .output-container.stretched::before { display: none; }
  /* No padding-top on the scroller: a sticky element sticks to the scroller's padding edge, not its
     top, so a listing's or table's sticky header (file-listing.css, ObjectTable) stuck 16px down,
     with the rows it had scrolled past showing above it. The gap is a spacer that scrolls away. */
  .output-container {
    flex: 1;
    overflow-y: auto;
    scrollbar-gutter: stable;
    --view-pad: var(--spacing-md);
    padding: 0 var(--view-pad);
    min-height: 0;
  }
  .output-container::before {
    content: '';
    display: block;
    flex: none;
    height: var(--spacing-md);
  }

  .command-input-slot {
    display: contents;
  }

  .terminal .command-input-slot.input-hidden {
    display: none;
  }

  /* Input at the top: the command input sits directly on the scrolling output, as it does at the bottom — the pane's
     headers (title, shelf, console header, notices) stay above it, never between the entry and the list. The output
     is ordered last, so the entry (the last in-flow item in the markup) lands just above it. */
  .terminal.input-top .command-input-slot {
    display: block;
  }
  .terminal.input-top .output-container {
    order: 1;
  }
  /* The list's head is what meets the entry here: no spacer above the newest output. */
  .terminal.input-top .output-container::before {
    height: 0;
  }
  /* A pane that is a tab group keeps its output inside the group, so the group is what goes last. */
  .terminal.input-top > :global(.pane-tabs.tabbed) {
    order: 1;
  }

  .exec-slot.lifting { opacity: 0.45; }
  .lift-label {
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    padding: 2px var(--spacing-md, 12px);
  }
  .drop-refused,
  .drop-back-line {
    position: fixed;
    left: 50%;
    bottom: 64px;
    transform: translateX(-50%);
    z-index: 60;
    padding: 6px 12px;
    border-radius: 6px;
    background: var(--bg-elevated, #202124);
    border: 1px solid var(--border, #3c4043);
    color: var(--fg-secondary, #c4c7c5);
    font-size: 12px;
    pointer-events: none;
  }
  /* The shell's own header stays on top: the entry is inset INSIDE the frame, under its header, never above it. */
  .terminal.input-top > .pane-title.lone {
    order: -3;
  }

</style>
