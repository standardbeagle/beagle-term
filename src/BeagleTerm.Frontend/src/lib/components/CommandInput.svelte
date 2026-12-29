<script lang="ts">
  import { tabArrival, type TabArrival } from '$lib/utils/tab-arrival';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { collapseHome, formatPlacePath, isCaseInsensitivePlatform, splitPlacePath } from '$lib/utils/path-display';
  import { terminalPlaceOf } from '$lib/stores/process-identity';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { onMount, tick, flushSync, getContext, untrack } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { EnhanceKey, ExecutionTarget, PtyRouteHandler } from '$lib/stores/execution-actions.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import type { CompletionResult, CompletionItem, CompletionsResultPayload } from '$lib/types';
  import { getPlaceholder, LINK_DOWN_PLACEHOLDER, withConnectElapsed } from '$lib/utils/placeholder';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import { resolveDropdownPlacement, DEFAULT_PLACEMENT_LIMITS, HELP_PLACEMENT_LIMITS } from '$lib/utils/dropdown-placement';
  import { getSlashCommandCompletions } from '$lib/utils/ai-commands';
  import { computePhantomSuffix } from '$lib/utils/phantom-text';
  import { bashTabAction } from '$lib/utils/bash-tab';
  import { fetchCommandHelp } from '$lib/stores/command-help';
  import { fetchEnhancedPreview, type EnhancedPreview } from '$lib/stores/enhanced-commands';
  import { dismissalAfterEdit, helpMode, helpShows, sameHelp } from '$lib/utils/command-help';
  import type { CommandHelpAtCursor } from '$lib/types/command-help';
  import CommandHelpPopup from './CommandHelpPopup.svelte';
  import { commandForm } from '$lib/stores/command-form.svelte';
  import { assistOn, assistParameterHints, assistTips } from '$lib/stores/assist-preferences.svelte';
  import { parameterHints, withParameter } from './assist/assist-model';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { queryBashModeStatus } from '$lib/utils/bash-mode-status';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { typingAheadVerdict, type TypingAhead } from '$lib/utils/typing-ahead';
  import { isTerminalFocused, TERMINAL_ESCAPE_CHORD } from '$lib/utils/terminal-focus';
  import ConsoleTarget from './ConsoleTarget.svelte';
  import { consoleStore, cliOf, LINK_DOWN, NO_ANSWER, type ConsoleRefusal } from '$lib/stores/console.svelte';
  import type { DesktopProcess } from '$lib/types/desktop';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import { tellNotSent } from '$lib/stores/send-refusals';
  import { addMachineTo } from '$lib/stores/console-add';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { completeMachine, matchMachine, parseOneShot, type ConsoleMachine } from '$lib/utils/console-target';
  import { targetHistory } from '$lib/utils/console-history';
  import { createHistoryKeys, type ReverseSearchView } from '$lib/utils/command-history-keys';
  import { searchHistory } from '$lib/stores/history-search';
  import { parseCommandLine } from '$lib/utils/command-line';
  import { groupCompletions } from '$lib/utils/completion-groups';
  import { onSmartCdJump, cdLineFor, retargetForJump, type SmartCdJump } from '$lib/stores/smart-cd-jumps';
  import { sessionStore } from '$lib/stores/session.svelte';
  import { splitOptionsFor } from '$lib/stores/pane-actions';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { CLI_TAB } from '$lib/utils/pane-tabs';
  import { sessionManagerStore as smStore } from '$lib/stores/session-manager.svelte';
  import { launchConfirms, launchConfirmText } from '$lib/stores/launch-confirm.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { stopControlLabel, type StopControl } from '$lib/utils/execution-stop';
  import { unsentLines, type UnsentLine } from '$lib/stores/unsent-lines';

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

  // Prompt context (cwd + git branch). This lives with the input because it IS
  // the prompt — it's per-session/per-desktop, not global. The status bar used
  // to show it, which read confusingly as global state across desktops.
  const promptProcess = $derived(desktopStore.activeForegroundProcess);
  // The desktop's CLI (docs/features/cli.md). When it is in front, the entry runs the next command on its target
  // machine, in that machine's shell; an extra shell in front keeps its own minimal entry (its own shell, the old
  // PS / bash toggle).
  // THIS bar's desktop, not the one in front: every desktop keeps its bar mounted, and a line that waited for its host
  // still belongs to the console it was typed in.
  const cli = $derived(cliOf(desktopId ? desktopStore.desktops.find((d) => d.id === desktopId) : desktopStore.activeDesktop));
  const isCli = $derived(!!cli && promptProcess?.id === cli.id);
  const cliMachines = $derived(isCli ? consoleStore.machinesOf(cli) : []);
  // `@buildhost3 cmd` names one command's machine; read only at the very start of the line.
  const oneShotToken = $derived(isCli ? parseOneShot(desktopStore.inputBuffer) : { kind: 'none' as const });
  const oneShotMatch = $derived(oneShotToken.kind === 'token' ? matchMachine(oneShotToken, cliMachines) : null);
  const oneShot = $derived<ConsoleMachine | null>(oneShotMatch?.kind === 'one' ? oneShotMatch.machine : null);
  const unknownOneShot = $derived(oneShotToken.kind === 'token' && oneShotMatch?.kind !== 'one' ? oneShotToken.name : null);
  /** effectiveTarget = oneShot ?? consoleTarget: everything the entry shows reads this one. */
  const effectiveMachine = $derived(isCli ? oneShot ?? consoleStore.targetOf(cli) : undefined);
  const promptSmId = $derived(isCli ? consoleStore.sessionManagerOf(effectiveMachine, cli) : promptProcess?.sessionManagerId);
  /** Where the command starts in the line: after an `@machine ` that names one. */
  const oneShotLength = $derived(oneShot && oneShotToken.kind === 'token' ? oneShotToken.tokenLength : 0);
  // `@bu` completes from two characters (Tab takes it).
  const machineGhost = $derived(isCli && oneShotToken.kind === 'pending' ? completeMachine(oneShotToken.partial, cliMachines) : null);
  // ↑/↓ recall the effective target's shell: for another machine, the commands the CLI ran there.
  const targetCommands = $derived(isCli && effectiveMachine && !effectiveMachine.home && cli
    ? targetHistory(desktopStore.executionsForDesktop(desktopId ?? ''), effectiveMachine.hostKey,
      desktopStore.clearedCommandsForDesktop(desktopId ?? '')) : null);
  let targetHistoryIndex = $state(-1);

  // Shell-style history keys (command-history-keys.ts): ↑/↓ with text typed, Ctrl+R, Ctrl+C / Esc on a typed line.
  // The entries come from the session's host (sm:history-search): the history `!!` expands against and `history` prints.
  let searchView = $state<ReverseSearchView | null>(null);
  function plainRecall(direction: 'up' | 'down') {
    const list = targetCommands;
    if (!list) {
      desktopStore.navigateHistory(direction);
      return;
    }
    // ↑/↓ recall the effective target's shell: for another machine, the commands the CLI ran there.
    if (list.length === 0) return;
    let i = targetHistoryIndex < 0 ? list.length : targetHistoryIndex;
    i = direction === 'up' ? Math.max(0, i - 1) : Math.min(list.length, i + 1);
    targetHistoryIndex = i;
    desktopStore.setInput(i >= list.length ? '' : list[i]);
  }
  function setLineAtEnd(line: string) {
    desktopStore.setInput(line);
    void tick().then(() => {
      if (!inputElement || inputElement.value !== line) return;
      inputElement.setSelectionRange(line.length, line.length);
      syncOverlayScroll();
    });
  }
  const historyKeys = createHistoryKeys({
    getLine: () => desktopStore.inputBuffer,
    setLine: setLineAtEnd,
    search: (step, signal) => searchHistory(promptSmId, step, signal),
    plainUp: () => plainRecall('up'),
    plainDown: () => plainRecall('down'),
    resetPlain: () => { targetHistoryIndex = -1; desktopStore.resetHistoryNavigation(); },
    run: (line) => { void handleExecute(line); },
    onSearchChange: (view) => { searchView = view; },
  });
  /** What stands in the folder's place while the machine the line goes to has no shell: the bar keeps its line. */
  const targetWithoutShell = $derived.by(() => {
    if (!isCli || !effectiveMachine || effectiveMachine.home) return undefined;
    const status = consoleStore.statusOf(effectiveMachine, cli);
    return status === 'connecting' ? 'connecting… · will start in ~' : status === 'failed' ? 'not connected' : undefined;
  });
  const promptSm = $derived(
    promptSmId
      ? sessionManagerStore.getSessionManager(promptSmId)
      : undefined,
  );
  const promptEnv = $derived(environmentStore.getInfo(promptProcess?.sessionId));
  // One session-owned cwd, read through the single accessor. The legacy env context is not a
  // cwd source at all: it is a separate runspace that never sees `cd`, so it both lags and
  // leaks across desktops, and having it as a fallback here while other call sites PREFERRED
  // it for local sessions is how the prompt and `/acp` ended up showing different directories.
  const promptRawCwd = $derived(sessionManagerStore.getCwd(promptSmId));
  // Collapse $HOME using the session manager's home (known from sm:connected, so the
  // collapse is stable from first paint) with the legacy env as fallback.
  const promptHome = $derived(promptSm?.env?.home ?? promptEnv?.home);
  // Case rules follow the SESSION's platform, not the browser's: a Windows session whose cwd
  // casing differs from its home casing must still collapse. Shared with the desktop cards so
  // the two cannot drift — the inline version here was a bare startsWith, which both missed
  // that and rendered /home/jdoe2 as "~2" by matching mid-segment.
  const promptCwd = $derived(
    collapseHome(
      promptRawCwd,
      promptHome,
      isCaseInsensitivePlatform(promptSm?.env?.platform ?? promptEnv?.platform),
    ),
  );
  const promptFolder = $derived(splitPlacePath(promptCwd));
  const promptGitBranch = $derived(promptEnv?.gitBranch);
  /**
   * The last command run on this session failed — decided by the daemon (`CommandFailureVerdict`) and held on the
   * session manager until the session's next command starts. The bar only draws it: an icon with a label, the theme's
   * warning tint, and a line saying what failed — most specifically "cd failed: still in <folder>", so a `cd` typo
   * cannot go unseen before the next command (an agent, a build) starts in the wrong project. The line takes the user
   * to the failed block.
   */
  const lastFailure = $derived(promptSm?.lastFailureCleared ? undefined : promptSm?.lastFailure);
  /** Takes the message off the bar. The command's block, its output and history stay; the next error shows again. */
  function clearFailure(): boolean {
    return !!lastFailure && !!promptSmId && sessionManagerStore.clearFailureMessage(promptSmId);
  }
  const lastFailureText = $derived.by(() => {
    const f = lastFailure;
    if (!f) return '';
    if (f.kind === 'folder-change') {
      const where = collapseHome(f.cwd, promptHome,
        isCaseInsensitivePlatform(promptSm?.env?.platform ?? promptEnv?.platform)) ?? f.cwd;
      return `${f.command} failed: still in ${where}`;
    }
    // The wire carries no command text; the block this page shows for the execution names it.
    const typed = desktopStore.executionsForDesktop(desktopId ?? '').find((e) => e.id === f.executionId)?.command ?? '';
    const name = typed.trim().split(/\s+/)[0]?.slice(0, 40) || 'Command';
    return f.exitCode !== 0 ? `${name} failed (exit ${f.exitCode})` : `${name} reported an error`;
  });
  /**
   * "Last cd failed. Start claude in ~/work/core/agnt anyway?" — the daemon asked before starting a program right after
   * a folder change that left the shell where it was (`LaunchAfterFailedCd`, sm:exec:confirm). The bar only asks:
   * Start (the default, Enter) resends the launch confirmed; Cancel (Escape) drops it and starts nothing.
   */
  const launchConfirm = $derived(launchConfirms.of(promptSmId));
  const launchConfirmWords = $derived.by(() => {
    const c = launchConfirm;
    if (!c) return '';
    const key = promptSm ? managerConnectionKey(promptSm) : undefined;
    return launchConfirmText(c, {
      home: promptHome,
      platform: promptSm?.env?.platform ?? promptEnv?.platform,
      host: key && key !== 'local' ? hostLabelOf(key, promptSm?.hostLabel) : null
    });
  });
  function startLaunch() {
    const c = launchConfirm;
    if (!c) return;
    desktopStore.confirmLaunch(c.executionId);
    inputElement?.focus();
  }
  function cancelLaunch() {
    const c = launchConfirm;
    if (!c) return;
    desktopStore.cancelLaunch(c.executionId);
    inputElement?.focus();
  }
  function showFailedBlock() {
    const id = lastFailure?.executionId;
    if (!id) return;
    const block = document.querySelector<HTMLElement>(
      `.desktop-content:not(.hidden) [data-execution-id="${id.replace(/["\\]/g, '\\$&')}"]`);
    block?.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }
  /**
   * Where the program running in front of this shell works (Decision 5): the newest live terminal started at its
   * prompt, by the one accessor. When it is somewhere else, the prompt says `shell` — the next typed command runs
   * HERE, and the running program is THERE (its header says where). The prompt is the shell's, never a third copy of
   * the program's place.
   */
  const runningLive = $derived(
    !promptProcess || promptProcess.type === 'pty' ? undefined : desktopStore.liveInlineDaemonIds(promptProcess.id).at(-1)
  );
  const runningPlace = $derived.by(() => {
    if (!promptProcess || !runningLive) return null;
    const place = terminalPlaceOf(runningLive, { sessionManagerId: promptProcess.sessionManagerId });
    return place.cwd || place.source === 'unknown' ? place : null;
  });
  /** What the running program is called, for the shell card's second row (the daemon's name for it). */
  const runningName = $derived((runningLive ? processActivity.nameOf(runningLive)?.name : undefined) || 'The running program');
  /**
   * The two-row card a press on `shell` opens (Decision 5): where the next command runs, and where the running program
   * works. Not a tooltip: a tap has no hover, and the two directories are exactly what differs.
   */
  let shellCardOpen = $state(false);
  let shellLabelEl: HTMLElement | undefined = $state();
  $effect(() => {
    if (!shellDiffers) shellCardOpen = false;
  });
  $effect(() => {
    if (!shellCardOpen) return;
    const onDown = (e: PointerEvent) => { if (!shellLabelEl?.parentElement?.contains(e.target as Node)) shellCardOpen = false; };
    // Stopped here: the card is the top layer, so the same Escape must not also reach the line or its error.
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); shellCardOpen = false; shellLabelEl?.focus(); } };
    window.addEventListener('pointerdown', onDown, true);
    window.addEventListener('keydown', onKey, true);
    return () => { window.removeEventListener('pointerdown', onDown, true); window.removeEventListener('keydown', onKey, true); };
  });
  const shellDiffers = $derived(!!runningPlace && !!promptRawCwd && runningPlace.cwd !== promptRawCwd);
  const runningPlaceText = $derived(runningPlace?.cwd
    ? formatPlacePath(runningPlace.cwd, runningPlace.home, runningPlace.platform)
    : 'an unknown directory');

  // Get the execute handler from Terminal context (for /x command interception)
  const executeHandler = getContext<
    ((command: string, target: ExecutionTarget | null) => Promise<boolean>) | undefined
  >('terminal-execute-handler');
  // How a command the backend routes to a PTY is opened. Present (inside a Terminal), it makes the
  // submit ask the backend to route in the same request; absent, the command runs in PowerShell.
  const ptyRouteFor = getContext<
    ((command: string, target: ExecutionTarget) => PtyRouteHandler) | undefined
  >('terminal-pty-route');

  const overlayManager = getOverlayManager();

  /** This desktop's own bash toggle; the desktop in front can be another one by the time a waiting line is sent. */
  function ownBashMode(): boolean {
    return (desktopId ? overlayManager.getOrCreateOverlay(desktopId) : overlayManager.activeOverlay)?.bashMode ?? false;
  }

  /** The page's own link to the backend. Down, a command cannot run anywhere, so none is taken. */
  const linkDown = $derived(connectionStore.bridgeStatus !== 'connected');
  /** The line that was submitted while the link was down. It stays in the entry; only the user runs it. */
  let heldLine = $state<string | null>(null);
  const heldShown = $derived(heldLine !== null && heldLine === desktopStore.inputBuffer);
  /**
   * The bar says something about the link, on a line of its own, and no hint shows beside it. While the link is down it
   * stays, line or no line: coming with the first key, it made the bar higher under the typing.
   */
  const linkNoteShown = $derived(heldShown || (linkDown && desktopStore.isSessionReady));

  /**
   * Puts a line that did not run back where it was typed, unless something else is being typed there. By tab: another
   * one may be in front by the time the answer is known.
   */
  function keepLine(typed: string, processId: string | undefined): void {
    if (processId && !desktopStore.inputOf(processId)) desktopStore.setInputOf(processId, typed);
  }

  /** True when the link is down: nothing is sent, and the line stays where it was typed. */
  function holdWhileLinkDown(typed: string, processId = desktopStore.captureExecutionTarget()?.processId): boolean {
    if (!linkDown) { heldLine = null; return false; }
    if (!typed.trim()) return true;
    keepLine(typed, processId);
    if (desktopStore.inputBuffer === typed) heldLine = typed;
    else tellNotSent();
    return true;
  }

  /**
   * An accept or a claim that did not go through. A line that never left the page goes back to the entry; one that got
   * no answer may have run, so it is said, and running it again is left to the user. `typed` is the whole line,
   * its `@machine` included: without it a second try would run somewhere else.
   */
  function commandNotTaken(typed: string, processId: string | undefined, refusal: ConsoleRefusal): void {
    // Said where it was typed, whatever is in front by now.
    const at = desktopId && processId ? { desktopId, processId } : undefined;
    if (refusal.reason === LINK_DOWN) {
      keepLine(typed, processId);
      heldLine = typed;
      return;
    }
    if (refusal.reason === NO_ANSWER) {
      keepLine(typed, processId);
      desktopStore.addCommandError(typed, 'BeagleTerm lost its link while sending this, so it may or may not have run. Check before you run it again.', at);
      return;
    }
    desktopStore.addCommandError(typed, refusal.message, at);
  }

  /**
   * Where a line submitted now runs, with the submit on record. Called at the keypress: a later submit is later.
   * `draft`: a line was already in the entry (a Rerun), so what is there is not typed ahead for this one.
   */
  function submitTarget(draft = false): ExecutionTarget | null {
    const target = desktopStore.captureExecutionTarget();
    // If this turns into a terminal (vim, htop, ssh), that terminal takes the keyboard when it
    // binds — unless the user has moved on by then (center-focus claimSpawn).
    // What is typed after this submit lives in THIS process's buffer, wherever the foreground goes.
    const submitter = target?.processId ?? null;
    typingAhead = submitter && target?.desktopId
      ? { processId: submitter, desktopId: target.desktopId, at: Date.now(), asked: centerFocus.userAskedSeq }
      : null;
    centerFocus.noteSubmit(target?.desktopId, submitter ? {
      read: () => draft ? '' : desktopStore.inputOf(submitter),
      clear: () => desktopStore.setInputOf(submitter, '')
    } : null);
    return target ? { ...target, submittedAt: Date.now() } : null;
  }

  /** `@machine /claude`: the slash command itself, and the target on that machine. Null for any other line. */
  function slashAt(line: string, target: ExecutionTarget): { command: string; target: ExecutionTarget } | null {
    const token = parseOneShot(line);
    if (token.kind !== 'token' || !token.rest.trimStart().startsWith('/')) return null;
    const hit = matchMachine(token, consoleStore.machinesOf(cli));
    return hit.kind === 'one' ? { command: token.rest, target: { ...target, shell: shellOn(hit.machine, cli) } } : null;
  }

  /** The machine's shell as a target names it; undefined for the console's own. */
  function shellOn(machine: ConsoleMachine, cliRow: DesktopProcess | undefined): ExecutionTarget['shell'] {
    if (machine.home) return undefined;
    return { sessionManagerId: consoleStore.sessionManagerOf(machine, cliRow), hostKey: machine.hostKey, processId: machine.processId };
  }

  /**
   * Handle command execution with /x interception.
   * If the command is a /x command and the handler is available, it will be
   * handled by the Terminal component. Otherwise, normal execution proceeds.
   *
   * `enhance` is the key that sent the line, for its host to pick between the enhanced view and the standard
   * command (docs/features/enhanced-commands.md); null always runs the standard command.
   * `from` is a target captured at an earlier keypress, whose line is already out of the input; `onMachine` is the
   * CLI's machine at that keypress.
   */
  async function handleExecute(command: string, enhance: EnhanceKey | null = 'enter', from?: ExecutionTarget | null,
    onMachine: ConsoleMachine | undefined = consoleStore.targetOf(cli)) {
    if (holdWhileLinkDown(command, from?.processId)) return;
    // WHERE this command runs is decided now, at the keypress, and carried through the await
    // below and into the PTY route. The backend's routing can wait up to 30s behind a running
    // command; reading the active tab after it sent the command to whatever the user had switched
    // to in the meantime — possibly a different host.
    const target = from ?? submitTarget();
    // The keypress is when the user submitted, and what fe.cmd.* measure from.
    const submittedAt = performance.now();
    // Bash mode preference from this desktop's overlay, read at the same moment for the same
    // reason. If no overlay exists (no active desktop), default to false (pure PowerShell)
    // rather than silently enabling bash transpilation.
    const bashMode = ownBashMode();

    // Clear input immediately for instant feedback — don't wait for async resolution
    if (!from) desktopStore.setInput('');
    historyKeys.reset();
    targetHistoryIndex = -1;

    // Check if there's an execute handler that wants to intercept this command
    if (executeHandler) {
      const at = target && cli && target.processId === cli.id ? slashAt(command, target) : null;
      const handled = await executeHandler(at?.command ?? command, at?.target ?? target);
      if (handled) {
        // Command was handled (e.g., /x command for PTY mode)
        return;
      }
    }

    // A panel in front of this pane (the view the last line opened) would hide what this line prints.
    if (target) paneTabs.select(target.desktopId, target.processId, CLI_TAB);

    // The CLI: the command runs on its target machine (or the line's `@machine`), in that machine's shell, in
    // the order the desktop's daemon hands out.
    if (target && cli && target.processId === cli.id && !consoleStore.isUnsupported(cli.id) && consoleStore.settingsOf(cli.id)) {
      await runOnCliMachine(target, command, submittedAt, enhance, onMachine);
      return;
    }

    // Normal execution, on the captured tab. executeOn drops the command with a notice if that
    // tab closed while the handler was out; it never reroutes it.
    if (target) {
      desktopStore.executeOn(target, command, bashMode, submittedAt, ptyRouteFor?.(command, target), enhance ?? undefined);
    }
  }

  /**
   * The other key (`command:alternate`, Ctrl+Enter). A line with an enhanced view runs what Enter would not, in place;
   * any other line keeps the CLI's Ctrl+Enter, a new pane. Its host says which, so a line sent before the answer to
   * the hint's question arrived waits for one.
   */
  async function runAlternate(line: string) {
    // Before the entry is emptied: a line that cannot be sent stays in it.
    if (holdWhileLinkDown(line)) return;
    const cliRow = isCli ? cli : undefined;
    const onMachine = consoleStore.targetOf(cliRow);
    const known = previewed?.line === line ? previewed.match : undefined;
    const ask = enhanceQuestion(line);
    const hostKey = effectiveMachine && !effectiveMachine.home ? effectiveMachine.hostKey : undefined;
    clearCompletions();
    desktopStore.setInput('');
    if (!line.trim()) return;
    const target = submitTarget();
    // Elsewhere than the CLI, Ctrl+Enter without a rule is Enter: the host needs no asking.
    let match: EnhancedPreview | true | null | undefined = !cliRow ? true : known;
    if (match === undefined) {
      // The entry is empty already, so Ctrl+C takes the line back while its host is asked, too.
      const unsent = target ? unsentLines.open(target.processId, () => desktopStore.addWithdrawn(target, ask.command, hostKey, line)) : null;
      try {
        match = await fetchEnhancedPreview(ask.sessionManagerId, ask.command, ask.bashMode, { timeoutMs: 2_000 });
      } finally {
        unsent?.close();
      }
      if (unsent?.withdrawn) return;
    }
    if (match && target) await handleExecute(line, 'other', target, onMachine);
    else if (cliRow) await runInPane(line, cliRow, target?.submittedAt, onMachine);
  }

  /** The line as its host will read it: an `@machine` in front names the host and is not part of the command. */
  function enhanceQuestion(line: string) {
    const token = isCli ? parseOneShot(line) : null;
    const bashPreference = overlayManager.activeOverlay?.bashMode ?? false;
    return {
      sessionManagerId: promptSmId,
      command: token?.kind === 'token' && oneShot ? token.rest : line,
      bashMode: isCli ? consoleStore.shellOf(cli, bashPreference) === 'ps-bash' : bashPreference
    };
  }

  /** What the typed line would open, for the hint in the bar: only ever shown beside the line it was asked for. */
  let previewed = $state<{ line: string; match: EnhancedPreview | null } | null>(null);
  $effect(() => {
    const line = desktopStore.inputBuffer;
    // The rules it is judged by: an edit in Settings asks again.
    void settingsStore.enhancedCommands;
    previewed = null;
    if (!inputFocused || !line.trim() || !desktopStore.isSessionReady) return;
    const ask = enhanceQuestion(line);
    const request = new AbortController();
    const timer = setTimeout(async () => {
      const match = await fetchEnhancedPreview(ask.sessionManagerId, ask.command, ask.bashMode, { signal: request.signal });
      if (!request.signal.aborted) flushSync(() => { previewed = { line, match }; });
    }, HELP_DEBOUNCE_MS);
    return () => { clearTimeout(timer); request.abort(); };
  });
  const alternateKey = keybindingsStore.getKeysForAction('command:alternate');
  const clearErrorKey = keybindingsStore.getKeysForAction('command:clear-error');
  const enhancedHint = $derived.by(() => {
    const match = previewed?.line === desktopStore.inputBuffer ? previewed.match : null;
    if (!match || match.unavailable) return null;
    const does = (choice: 'enhanced' | 'standard') => (choice === 'enhanced' ? match.title : 'standard');
    return { enter: does(match.enter), other: match.other === match.enter ? null : does(match.other) };
  });

  /**
   * The CLI's Ctrl+Enter: the line runs as a terminal in a new pane to the right, on the effective target (the force-PTY path
   * with a pane placement), accepted in the CLI's order like any command.
   */
  async function runInPane(line: string, cliRow: NonNullable<typeof cli>, submittedAt: number | undefined, onMachine: ConsoleMachine | undefined) {
    if (!line.trim() || !desktopId) return;
    if (holdWhileLinkDown(line, cliRow.id)) return;
    const token = parseOneShot(line);
    const hit = token.kind === 'token' ? matchMachine(token, consoleStore.machinesOf(cliRow)) : null;
    const machine = hit?.kind === 'one' ? hit.machine : onMachine;
    const command = hit?.kind === 'one' && token.kind === 'token' ? token.rest : line;
    if (!machine) return;
    const target: ExecutionTarget = { desktopId, processId: cliRow.id, submittedAt };
    const unsent = unsentLines.open(cliRow.id, () =>
      desktopStore.addWithdrawn(target, command, machine.home ? undefined : machine.hostKey, line));
    try {
      const accepted = await consoleStore.accept(cliRow, machine.hostKey, command, 'pane-right');
      if (accepted && 'message' in accepted) { if (!unsent.withdrawn) commandNotTaken(line, cliRow.id, accepted); return; }
      if (accepted ? !(await claimed(cliRow, accepted.acceptId, line, target, unsent)) : unsent.withdrawn) return;
    } finally {
      unsent.close();
    }
    const smId = consoleStore.sessionManagerOf(machine, cliRow);
    const sm = smId ? smStore.getSessionManager(smId) : undefined;
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
    const [executable, ...args] = parseCommandLine(command);
    desktopStore.createPtyProcess(desktopId, executable, args, undefined, {
      name: command, byUser: true, ...(submittedAt !== undefined ? { submittedAt } : {}), ...(source ? { source } : {}), beside: cliRow.id, split: splitOptionsFor('right')
    });
  }

  /**
   * The smart cd decided a place on another host (smart-cd-jumps.ts): this console retargets to that host — adding it,
   * through its saved connection when there is one, and connecting it in the background when it is not one of the
   * console's machines — and runs the cd there. A command for a machine still connecting waits for it (dispatch).
   */
  async function performSmartCdJump(processId: string, jump: SmartCdJump) {
    const cliRow = cli;
    if (!cliRow || (consoleStore.shellInfo(processId)?.cliId ?? processId) !== cliRow.id) return;
    const line = cdLineFor(jump.path);
    const outcome = await retargetForJump(cliRow, jump, {
      machinesOf: (c) => consoleStore.machinesOf(c),
      setTarget: (c, hostKey) => consoleStore.setTarget(c, hostKey, null),
      addMachine: (c, other) => addMachineTo(c, other),
      profileIdFor: (hostKey) => sessionStore.profiles.find((p) => p.connectionKey === hostKey)?.id
    });
    if (!desktopId) return;
    // On the console that asked: adding a machine takes a moment, and the user may be on another desktop by now.
    const target: ExecutionTarget = { desktopId, processId: cliRow.id };
    if ('message' in outcome) { desktopStore.addCommandError(line, outcome.message, target); return; }
    await dispatch(target, outcome.machine, line, performance.now(), null);
  }
  $effect(() => onSmartCdJump((processId, jump) => { void performSmartCdJump(processId, jump); }));

  /** What the entry asks before sending anything (an unknown `@word`, a disconnected target). Never silent. */
  let entryQuestion = $state<{ text: string; actions: { label: string; run: () => void }[] } | null>(null);

  async function runOnCliMachine(target: ExecutionTarget, line: string, submittedAt: number, enhance: EnhanceKey | null, onMachine: ConsoleMachine | undefined) {
    const cliRow = cli!;
    const token = parseOneShot(line);
    let machine = onMachine;
    let command = line;
    if (token.kind === 'token') {
      const hit = matchMachine(token, consoleStore.machinesOf(cliRow));
      if (hit.kind === 'one') {
        machine = hit.machine;
        command = token.rest;
      } else {
        const home = onMachine;
        entryQuestion = {
          text: hit.kind === 'ambiguous' ? `More than one machine is named ${token.name}. Pick it from the machine list.`
            : `No machine named ${token.name}.`,
          actions: [
            { label: `Run it as typed on ${home?.label ?? 'this machine'}`, run: () => { entryQuestion = null; void dispatch(target, home, line, submittedAt, enhance); } },
            { label: 'Cancel', run: () => { entryQuestion = null; keepLine(line, target.processId); } }
          ]
        };
        return;
      }
    }
    if (!command.trim()) return;
    await dispatch(target, machine, command, submittedAt, enhance, false, line);
  }

  const TOO_LATE = 'Ctrl+C came too late: another window of this desktop had already taken it.';

  /** The daemon's row of a line Ctrl+C took back. Another window can have started it by then: that is said. */
  function giveBack(cliRow: DesktopProcess, acceptId: string, typed: string, target: ExecutionTarget, message = TOO_LATE): void {
    consoleStore.withdraw(cliRow, acceptId, () => desktopStore.addCommandError(typed, message, target));
  }

  /**
   * Whether this window runs the accepted command. A claim that got no answer is said, never taken for a yes. A line
   * Ctrl+C took back is not claimed, and one taken back while the claim was out is not run.
   */
  async function claimed(cliRow: DesktopProcess, acceptId: string, typed: string, target: ExecutionTarget, unsent: UnsentLine): Promise<boolean> {
    if (unsent.withdrawn) { giveBack(cliRow, acceptId, typed, target); return false; }
    const claim = await consoleStore.claimToRun(cliRow, acceptId);
    if (unsent.withdrawn) {
      if (claim === 'taken') desktopStore.addCommandError(typed, TOO_LATE, target);
      // No answer: this window runs nothing, and whose claim went through is not known.
      else if (typeof claim === 'object') giveBack(cliRow, acceptId, typed, target, 'BeagleTerm lost its link during Ctrl+C. Another window of this desktop may have run it.');
      return false;
    }
    if (claim === 'mine') return true;
    // The owner has the row, so another window may have started it: never "has not run".
    if (typeof claim === 'object') commandNotTaken(typed, target.processId, { ...claim, reason: NO_ANSWER });
    return false;
  }

  async function dispatch(target: ExecutionTarget, machine: ConsoleMachine | undefined, command: string, submittedAt: number, enhance: EnhanceKey | null, asPwsh = false, typed = command) {
    const cliRow = cli;
    if (!cliRow || !machine) return;
    const bash = consoleStore.shellOf(cliRow, ownBashMode()) === 'ps-bash';
    const status = consoleStore.statusOf(machine, cliRow);
    if (status === 'failed') {
      // Runs nothing, and never re-routes it: the user picks.
      entryQuestion = {
        text: `${machine.label} is disconnected.`,
        actions: [
          { label: 'Pick another machine', run: () => { entryQuestion = null; keepLine(command, target.processId); consoleUi.openTarget(); } },
          { label: 'Dismiss', run: () => { entryQuestion = null; keepLine(command, target.processId); } }
        ]
      };
      return;
    }
    // From here until a host is asked to run it, Ctrl+C takes the line back.
    let stopWaiting: (() => void) | null = null;
    let waits = false;
    const unsent = unsentLines.open(target.processId, () => {
      stopWaiting?.();
      desktopStore.addWithdrawn(target, command, machine.home ? undefined : machine.hostKey, typed);
    });
    try {
      // ps-bash where PsBash did not load on that machine: nothing runs under the other syntax silently.
      if (bash && !machine.home && !asPwsh) {
        const smId = consoleStore.sessionManagerOf(machine, cliRow);
        const st = smId ? await queryBashModeStatus(smId) : null;
        if (unsent.withdrawn) return;
        if (st && !st.loaded) {
          entryQuestion = {
            text: `PsBash didn't load on ${machine.label}.`,
            actions: [
              { label: 'Run this as pwsh', run: () => { entryQuestion = null; void dispatch(target, machine, command, submittedAt, enhance, true, typed); } },
              { label: 'Cancel', run: () => { entryQuestion = null; keepLine(command, target.processId); } }
            ]
          };
          return;
        }
      }
      const accepted = await consoleStore.accept(cliRow, machine.hostKey, command);
      if (accepted && 'message' in accepted) {
        if (!unsent.withdrawn) commandNotTaken(typed, target.processId, accepted);
        return;
      }
      const shellBash = !asPwsh && bash;
      const run = async (sessionManagerId: string | undefined) => {
        // Claimed before it runs, so a second window dispatching the same row runs it once.
        if (accepted ? !(await claimed(cliRow, accepted.acceptId, typed, target, unsent)) : unsent.withdrawn) return;
        const routed: ExecutionTarget = {
          ...target,
          // The machine this line was dispatched to, which an `@machine` or a jump makes another than the prompt's.
          shell: machine.home ? undefined : { ...shellOn(machine, cliRow), sessionManagerId, hostKey: machine.hostKey },
          ...(accepted ? { consoleSeq: accepted.seq, acceptId: accepted.acceptId } : {})
        };
        desktopStore.executeOn(routed, command, shellBash, submittedAt, ptyRouteFor?.(command, routed), enhance ?? undefined);
      };
      const sm = consoleStore.sessionManagerOf(machine, cliRow);
      // Taken back while it was accepted: `run` gives the row back, and nothing waits for a machine.
      if (sm || machine.home || unsent.withdrawn) {
        await run(sm);
        return;
      }
      const neverConnected = () => {
        if (accepted) void consoleStore.claim(cliRow, accepted.acceptId, 'failed', 'never-connected');
        desktopStore.addCommandError(command, `failed · ${machine.label} never connected`, target);
      };
      // It failed, or was closed, while the line was accepted: no news of it will come any more.
      if (consoleStore.statusOf(machine, cliRow) === 'failed' || (machine.processId && !consoleStore.shellInfo(machine.processId))) {
        neverConnected();
        return;
      }
      // Still connecting: the accepted row waits with the daemon and starts by itself when the shell is up, in ~.
      waits = true;
      const clearWaiting = consoleUi.noteWaiting(cliRow.id, machine.label, command);
      const off = consoleStore.onShellSettled((processId) => {
        if (processId !== machine.processId) return;
        off();
        stopWaiting = null;
        clearWaiting();
        const ready = consoleStore.sessionManagerOf(machine, cliRow);
        if (!ready) {
          unsent.close();
          neverConnected();
          return;
        }
        void run(ready).finally(() => unsent.close());
      });
      stopWaiting = () => {
        off();
        clearWaiting();
        if (accepted) giveBack(cliRow, accepted.acceptId, typed, target);
      };
    } finally {
      if (!waits) unsent.close();
    }
  }

  let inputElement: HTMLTextAreaElement;
  let overlayElement = $state<HTMLDivElement | undefined>(undefined);
  let rootElement = $state<HTMLDivElement | undefined>(undefined);
  let wasExecuting = false;
  let inputFocused = $state(false);
  /** The entry names the key that brings the keyboard to it. */
  const focusHintShown = $derived(!busy && !inputFocused && !!hintCombo && desktopStore.isSessionReady && !linkNoteShown);

  // Past ten rows the textarea scrolls; the mirror behind it does not, so it has to be
  // scrolled by hand or the phantom suffix stops tracking the caret on long input.
  function syncOverlayScroll() {
    if (overlayElement && inputElement) {
      overlayElement.scrollTop = inputElement.scrollTop;
      overlayElement.scrollLeft = inputElement.scrollLeft;
    }
  }

  // Completion state
  let completions = $state<CompletionItem[]>([]);
  let completionResult = $state<CompletionResult | null>(null);
  let selectedIndex = $state(-1);
  let showDropdown = $state(false);
  let phantomText = $state('');
  // The last popup's rows, kept on screen (read-only) while the next reply is in flight. Clearing
  // the popup on every keystroke made it vanish and reappear ~150ms+ later — a flicker on each
  // character. Only the paint is retained: `completions`/`completionResult` are cleared at once so
  // no key can apply a list whose offsets belong to the previous input.
  let ghostCompletions = $state<CompletionItem[]>([]);
  // Whether the engine has answered for the input as it is now. Parameter help waits for it: until then the
  // answer may be a list of directories, which is what the user is looking for.
  let completionsAnswered = $state(false);
  // The completion request currently in flight. Superseded on every keystroke: a request the
  // user has already typed past is not merely stale, it is wrong, so it is aborted rather than
  // left to race the new one.
  let inFlightCompletion: AbortController | null = null;
  let debounceTimer: ReturnType<typeof setTimeout> | null = null;
  // Blur hides the dropdown after a grace period (so a click on an item lands first). The timer
  // must die when focus comes back: left running, a blur-then-refocus followed by Tab within the
  // grace period opened the dropdown only for the old blur to close it — phantom text, no list.
  let blurTimer: ReturnType<typeof setTimeout> | null = null;

  // Signature help for the command under the caret (CommandHelpPopup). Asked for a beat after
  // typing or moving the caret stops, superseded like completions — an abandoned ask is aborted
  // all the way to the daemon, so it never holds the runspace ahead of the next command.
  let commandHelp = $state<CommandHelpAtCursor | null>(null);
  let helpTimer: ReturnType<typeof setTimeout> | null = null;
  let inFlightHelp: AbortController | null = null;
  // Escape hides the popup for THAT command until the line names another one (or F1 asks again):
  // hiding it only until the next keystroke would make Escape mean nothing.
  let helpDismissedFor = $state<string | null>(null);
  const HELP_DEBOUNCE_MS = 250;

  // PsBash runtime module status — queried per session
  let psBashLoaded = $state(true);
  let psBashError = $state<string | null>(null);

  // Clear completions and cancel debounce when desktop becomes hidden.
  // Unsubscribed on destroy so a remount never stacks a second registration.
  const desktopLifecycle = getDesktopLifecycle();
  $effect(() => desktopLifecycle?.onHide(() => {
    if (debounceTimer) { clearTimeout(debounceTimer); debounceTimer = null; }
    clearCompletions();
    clearCommandHelp();
  }) ?? undefined);

  function clearCommandHelp() {
    if (helpTimer) { clearTimeout(helpTimer); helpTimer = null; }
    inFlightHelp?.abort();
    inFlightHelp = null;
    commandHelp = null;
  }

  function scheduleCommandHelp() {
    if (helpTimer) clearTimeout(helpTimer);
    helpTimer = setTimeout(() => {
      helpTimer = null;
      void requestCommandHelp();
    }, HELP_DEBOUNCE_MS);
  }

  async function requestCommandHelp(force = false) {
    const input = desktopStore.inputBuffer;
    const cursor = inputElement?.selectionStart ?? input.length;
    // Slash commands are the app's, not PowerShell's: the dropdown already describes them.
    if (!input.trim() || input.trimStart().startsWith('/') || !desktopStore.isSessionReady) {
      if (commandHelp) commandHelp = null;
      return;
    }

    inFlightHelp?.abort();
    if (isCli && !promptSmId) {
      if (commandHelp) commandHelp = null;
      return;
    }
    const typedAt = oneShotLength;
    const request = new AbortController();
    inFlightHelp = request;
    const help = await fetchCommandHelp(
      promptSmId, input.slice(typedAt), Math.max(0, cursor - typedAt), request.signal);
    if (request.signal.aborted) return;
    inFlightHelp = null;

    const name = help?.command?.name ?? null;
    if (force) helpDismissedFor = null;
    else if (helpDismissedFor && name !== helpDismissedFor) helpDismissedFor = null;
    const next = help && name !== helpDismissedFor ? help : null;
    // A reply callback, outside any Svelte event: paint now (flush-sync rule).
    if (!sameHelp(commandHelp, next)) flushSync(() => { commandHelp = next; });
  }

  // Inline parameter hints: what the command being typed still needs, from the help the popup already asked for.
  // They sit at the input's right edge, so they share the screen with the help popup above it, but not with an
  // open completion list (the thing a Tab is about to act on).
  const hints = $derived(
    assistOn(assistParameterHints) && inputFocused && desktopStore.inputBuffer.trim() && !(showDropdown && completions.length > 0)
      ? parameterHints(commandHelp, desktopStore.inputBuffer)
      : []
  );

  function addParameter(name: string) {
    desktopStore.setInput(withParameter(desktopStore.inputBuffer, name));
    inputElement?.focus();
  }

  /** Opens the line's command as a form (Ctrl+Shift+F, or the help popup's Form button). */
  function openForm() {
    const line = desktopStore.inputBuffer;
    if (!line.trim()) return;
    commandForm.open({ line, sessionManagerId: promptSmId });
  }

  function dismissCommandHelp() {
    helpDismissedFor = commandHelp?.command?.name ?? null;
    clearCommandHelp();
  }

  // Shown while typing in the bar, out of the completion list's way (they share the space above
  // the input, and the list is the thing a Tab is about to act on).
  // While the name is typed it says which command this is; once the command is entered it describes the
  // parameter being typed, and gets out of the way of any lookup of the value (`cd wo` wants directories).
  const helpVisible = $derived(
    inputFocused && helpShows(commandHelp, {
      listOpen: (showDropdown && completions.length > 1) || ghostCompletions.length > 1,
      answered: completionsAnswered,
      offered: [...completions, ...ghostCompletions].map((c) => c.resultType),
    }),
  );

  // A submitted or cleared line has no command under the caret.
  $effect(() => {
    const line = desktopStore.inputBuffer;
    if (!line.trim() && commandHelp) clearCommandHelp();
    helpDismissedFor = dismissalAfterEdit(untrack(() => helpDismissedFor), line);
  });

  // The popup measures for itself, like the list: the bar can sit at the top of the window
  // (Settings → Command input position) or anywhere a split put it, so above is a preference,
  // not a constant. Its limits differ from the list's (HELP_PLACEMENT_LIMITS).
  let helpPlacement = $state<'above' | 'below'>('above');
  let helpMaxHeight = $state(HELP_PLACEMENT_LIMITS.maxHeight);

  function updateHelpPlacement() {
    if (!rootElement) return;
    const resolved = resolveDropdownPlacement(placementBounds(rootElement), HELP_PLACEMENT_LIMITS);
    helpPlacement = resolved.placement;
    helpMaxHeight = resolved.maxHeight;
  }

  $effect(() => {
    // Moving the bar (top/bottom) re-runs this: a reorder is not a resize, so no observer sees it.
    void settingsStore.inputPosition;
    if (!helpVisible || !rootElement) return;
    return trackPlacement(updateHelpPlacement);
  });

  // The focuses nobody asked for — a command finished, the session came up — are OFFERS to the one
  // focus owner (center-focus.svelte.ts): they land only when focus is nowhere, so they never take
  // the keyboard from a field, the rail or another pane's terminal. And they are THIS desktop's:
  // `isExecuting` / `isSessionReady` describe the active desktop's foreground, so a desktop switch
  // or a foreground change flips them without anything having finished — every desktop's input
  // used to read that as "command done" and grab the keyboard (out of the rail, mid-switch).
  // An interactive program's own exit hands the keyboard back itself (InlinePtyTerminal).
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

  /** Applies a completion reply. Split out so the await in `requestCompletions` stays readable. */
  function applyCompletions(result: CompletionsResultPayload['result']): void {
    completionsAnswered = true;
    if (!result || result.completions.length === 0) {
      flushSync(() => clearCompletions());
      return;
    }

    const currentInput = desktopStore.inputBuffer;
    const { replacementIndex, replacementLength } = result;

    // Validate replacement range against current input — the user may have
    // typed more since the request was sent, making the offsets stale.
    if (isStaleReplacement(replacementIndex, replacementLength, currentInput)) {
      flushSync(() => clearCompletions());
      return;
    }

    // flushSync required: this runs from a message-bus callback (outside Svelte's event
    // system), so $state updates won't propagate to the DOM without an explicit flush.
    flushSync(() => {
      ghostCompletions = [];
      completionResult = result;
      completions = result.completions;
      selectedIndex = -1;
      updatePhantomText();
      if (result.completions.length > 1) {
        showDropdown = true;
      }
    });
  }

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
      if (debounceTimer) clearTimeout(debounceTimer);
      if (blurTimer) clearTimeout(blurTimer);
      if (helpTimer) clearTimeout(helpTimer);
      inFlightHelp?.abort();
      // Settle an in-flight completion rather than leaving it attached to a destroyed input.
      inFlightCompletion?.abort();
      inFlightCompletion = null;
    };
  });

  function updatePhantomText() {
    if (!completionResult || completions.length === 0) {
      phantomText = '';
      return;
    }

    const input = desktopStore.inputBuffer;
    const cursorPos = inputElement?.selectionStart ?? input.length;
    const displayIndex = selectedIndex >= 0 ? selectedIndex : 0;
    const completion = completions[displayIndex];

    // Only a completion that continues the typed text can be drawn as a ghost; see phantom-text.ts.
    phantomText = computePhantomSuffix(
      input,
      cursorPos,
      completionResult.replacementIndex,
      completionResult.replacementLength,
      completion.completionText,
    );
  }

  // The ghost belongs at the end of the input, so it has to follow the caret. The arrow keys,
  // Home and End clear the completion outright (handleKeyDown); a click that puts the caret
  // mid-line did not, and left the ghost hanging after text the caret was no longer at.
  function syncPhantomToCaret() {
    if (completionResult) updatePhantomText();
    scheduleCommandHelp();
  }

  // A caret moved by a key changes which argument it is on, so the popup follows it.
  function handleKeyUp(event: KeyboardEvent) {
    if (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === 'Home' || event.key === 'End') {
      scheduleCommandHelp();
    }
  }

  function isStaleReplacement(replacementIndex: number, replacementLength: number, input: string): boolean {
    return replacementIndex + replacementLength > input.length;
  }

  function clearCompletions() {
    ghostCompletions = [];
    completions = [];
    completionResult = null;
    selectedIndex = -1;
    showDropdown = false;
    phantomText = '';
    // Abort any in-flight request so a late reply cannot repopulate what we just cleared.
    inFlightCompletion?.abort();
    inFlightCompletion = null;
  }

  async function requestCompletions(fromTab = false) {
    const input = desktopStore.inputBuffer;
    const cursorPos = inputElement?.selectionStart ?? input.length;

    if (!input.trim()) {
      clearCompletions();
      return;
    }

    // Slash command completions are handled locally (no backend round-trip)
    const trimmed = input.trim();
    if (trimmed.startsWith('/') && !trimmed.includes(' ')) {
      const matches = getSlashCommandCompletions(trimmed);
      if (matches.length > 0) {
        flushSync(() => {
          ghostCompletions = [];
          completionResult = {
            replacementIndex: 0,
            replacementLength: trimmed.length,
            completions: matches.map(m => ({
              completionText: m.name + ' ',
              listItemText: m.name,
              resultType: 'command',
              toolTip: m.description,
            })),
          };
          completions = completionResult.completions;
          selectedIndex = -1;
          updatePhantomText();
          if (completions.length > 1) {
            showDropdown = true;
          }
        });
      } else {
        flushSync(() => clearCompletions());
      }
      return;
    }

    // Supersede the previous request. Completions are keystroke-rate, so an outstanding one is
    // answering a question the user has already moved past.
    inFlightCompletion?.abort();
    // A machine that is not connected yet knows nothing to offer, and another one's answer would be wrong.
    if (isCli && !promptSmId) {
      flushSync(() => clearCompletions());
      return;
    }
    const typedAt = oneShotLength;
    const request = new AbortController();
    inFlightCompletion = request;

    const outcome = await tryRequest<CompletionsResultPayload>(
      'sm:completions',
      {
        input: input.slice(typedAt),
        cursorPosition: Math.max(0, cursorPos - typedAt),
        // The shell the line will run in, as the prompt shows it. sm:* calls route through the bridge registry keyed by sessionManagerId.
        // activeSessionId is the process .sessionId (a different id space on remote
        // channels) and would miss the registry → fall back to the local bridge.
        sessionManagerId: promptSmId,
        // In bash mode the daemon completes a path the bash way (escaped names, ~, a / on directories).
        bashMode: completeAsBash,
      },
      { resultTypes: ['completions:result'], signal: request.signal }
    );

    if (request.signal.aborted) return;
    inFlightCompletion = null;

    if (!outcome.ok) {
      // A failed completion must not look like "no matches" forever, but it is also not worth
      // interrupting typing over — clear the popup and let the next keystroke retry.
      if (outcome.error.code !== 'aborted') flushSync(() => { clearCompletions(); completionsAnswered = true; });
      return;
    }
    const found = outcome.value.result;
    applyCompletions(found && typedAt ? { ...found, replacementIndex: found.replacementIndex + typedAt } : found);
    // A Tab that had to ask acts on the answer when it lands, as readline's does.
    // The list it opened is this Tab's own, so a first Tab never takes a row from it.
    if (fromTab && completeAsBash && completions.length > 0) flushSync(() => bashTab(false));
  }

  // Bash mode's Tab (bash-tab.ts): one match goes in, several insert what they share and list.
  function bashTab(listShown = showDropdown) {
    const action = bashTabAction(desktopStore.inputBuffer, completionResult, selectedIndex, listShown);
    switch (action.kind) {
      case 'apply':
        applyCompletion(action.index);
        return;
      case 'insert': {
        desktopStore.setInput(action.line);
        if (completionResult) completionResult = { ...completionResult, replacementLength: action.replacementLength };
        showDropdown = true;
        updatePhantomText();
        tick().then(() => inputElement?.setSelectionRange(action.caret, action.caret));
        return;
      }
      case 'list':
        showDropdown = true;
        return;
    }
  }

  function applyCompletion(index: number = selectedIndex >= 0 ? selectedIndex : 0) {
    if (!completionResult || completions.length === 0) return;

    const completion = completions[index];
    const input = desktopStore.inputBuffer;
    const { replacementIndex, replacementLength } = completionResult;

    // Guard: don't apply if the input has changed and offsets are stale
    if (isStaleReplacement(replacementIndex, replacementLength, input)) {
      clearCompletions();
      return;
    }

    const before = input.slice(0, replacementIndex);
    const after = input.slice(replacementIndex + replacementLength);
    const newInput = before + completion.completionText + after;

    desktopStore.setInput(newInput);
    clearCompletions();

    // Set cursor position after the inserted completion
    tick().then(() => {
      const newCursorPos = before.length + completion.completionText.length;
      inputElement?.setSelectionRange(newCursorPos, newCursorPos);
    });
  }

  function handleKeyDown(event: KeyboardEvent) {
    // The reverse search (Ctrl+R) takes every key while it is open; Ctrl+R opens it.
    if (searchView || (event.key.toLowerCase() === 'r' && event.ctrlKey && !event.altKey && !event.shiftKey && !event.metaKey)) {
      if (searchView) clearCompletions();
      if (historyKeys.handleKey(event) === 'handled') {
        event.preventDefault();
        return;
      }
    }

    // The bar is asking "Last cd failed. Start … anyway?": Enter starts (the default — the question must not block),
    // Escape cancels. A line typed meanwhile is the user moving on (a corrected `cd`): Enter cancels the launch and
    // runs what they typed.
    if (launchConfirm && !event.isComposing) {
      if (event.key === 'Escape') {
        event.preventDefault();
        cancelLaunch();
        return;
      }
      if (event.key === 'Enter' && !event.shiftKey) {
        const typed = (inputElement?.value ?? desktopStore.inputBuffer).trim();
        if (!typed) {
          event.preventDefault();
          startLaunch();
          return;
        }
        desktopStore.cancelLaunch(launchConfirm.executionId);
      }
    }
    // Tab completion handling
    if (event.key === 'Tab') {
      // Nothing to complete: to the start page, else on to the next control, as for someone who came here with Tab.
      if (completions.length === 0 && !desktopStore.inputBuffer.trim()) {
        if (!event.shiftKey && !tab.arrived && onEmptyTab?.()) event.preventDefault();
        return;
      }
      event.preventDefault(); // Any other Tab is the bar's own

      // Cancel any pending debounce so we don't race two completion requests
      // against the backend session lock (non-blocking Wait(0) rejects the
      // second request, returning a null result that clears the UI).
      if (debounceTimer) { clearTimeout(debounceTimer); debounceTimer = null; }

      if (completions.length > 0) {
        if (completeAsBash) bashTab();
        // Apply selected completion (works for single or multiple)
        else applyCompletion();
      } else {
        requestCompletions(true);
      }
      return;
    }

    // Ctrl+Space as alternative completion trigger (common in IDEs)
    if (event.key === ' ' && event.ctrlKey) {
      event.preventDefault();
      if (debounceTimer) { clearTimeout(debounceTimer); debounceTimer = null; }
      if (completions.length > 0) {
        showDropdown = true;
      } else if (desktopStore.inputBuffer.trim()) {
        requestCompletions();
      }
      return;
    }

    // Right arrow at end of input accepts phantom completion
    if (event.key === 'ArrowRight' && phantomText) {
      const cursorPos = inputElement?.selectionStart ?? 0;
      const inputLen = desktopStore.inputBuffer.length;
      if (cursorPos === inputLen) {
        event.preventDefault();
        applyCompletion();
        return;
      }
    }

    // Escape to close dropdown and clear completions
    if (event.key === 'Escape') {
      // An open list is its own layer: Escape closes it and nothing else. A bare ghost is not
      // a layer, so the same Escape that clears it also hides the help popup.
      const listOpen = showDropdown && completions.length > 1;
      if (completions.length > 0 || showDropdown) {
        event.preventDefault();
        clearCompletions();
        if (listOpen) return;
      }
      if (commandHelp) {
        event.preventDefault();
        dismissCommandHelp();
        return;
      }
      // An input method that is composing keeps Escape: it cancels its own text.
      if (event.defaultPrevented || event.isComposing) return;
      // Nothing open to close: Esc clears the typed line (kept as the line in progress for ↑).
      if (historyKeys.handleKey(event) === 'handled') {
        event.preventDefault();
        return;
      }
      // Last of all, on an empty line: the error of the last command. So Escape peels one layer per press: reverse
      // search, the launch question, the completion list, the help popup, the typed line, then this message.
      if (keybindingsStore.matchCommandAction(event) === 'command:clear-error' && clearFailure()) {
        event.preventDefault();
        return;
      }
    }

    // Ctrl+Shift+F: the command on the line as a form, prefilled with what is typed.
    if (event.key.toLowerCase() === 'f' && event.ctrlKey && event.shiftKey && !event.altKey) {
      event.preventDefault();
      openForm();
      return;
    }

    // F1 asks for the popup again — after an Escape, or before the debounce would.
    if (isCli && cli) {
      if (event.key === 'Tab' && machineGhost) {
        event.preventDefault();
        desktopStore.setInput(desktopStore.inputBuffer + machineGhost + ' ');
        return;
      }
    }

    // A completion picked from the list is Enter's to apply, in a shell of its own.
    if (keybindingsStore.matchCommandAction(event) === 'command:alternate' && (isCli || !(showDropdown && selectedIndex >= 0))) {
      event.preventDefault();
      void runAlternate(inputElement?.value ?? desktopStore.inputBuffer);
      return;
    }

    if (event.key === 'F1') {
      event.preventDefault();
      if (helpTimer) { clearTimeout(helpTimer); helpTimer = null; }
      void requestCommandHelp(true);
      return;
    }

    // Navigate completions with arrow keys when dropdown is open
    if (showDropdown && completions.length > 1) {
      if (event.key === 'ArrowDown') {
        event.preventDefault();
        selectedIndex = selectedIndex < completions.length - 1 ? selectedIndex + 1 : -1;
        updatePhantomText();
        scrollSelectedIntoView();
        return;
      }
      if (event.key === 'ArrowUp') {
        event.preventDefault();
        selectedIndex = selectedIndex < 0 ? completions.length - 1 : selectedIndex - 1;
        updatePhantomText();
        scrollSelectedIntoView();
        return;
      }
    }

    switch (event.key) {
      case 'Enter':
        if (!event.shiftKey) {
          event.preventDefault();
          // Read command from DOM element directly — Svelte $derived may lag
          // behind programmatic fills (e.g. Playwright fill()) that update the
          // store in the same event loop tick as the keydown.
          const currentInput = inputElement?.value ?? desktopStore.inputBuffer;
          // Only apply completion if user explicitly selected one (arrow keys / mouse)
          if (showDropdown && selectedIndex >= 0 && completionResult) {
            const completion = completions[selectedIndex];
            const { replacementIndex, replacementLength } = completionResult;
            // Guard: if input changed and offsets are stale, just execute as-is
            if (isStaleReplacement(replacementIndex, replacementLength, currentInput)) {
              clearCompletions();
              handleExecute(currentInput);
            } else {
              const completedCommand = currentInput.slice(0, replacementIndex) + completion.completionText + currentInput.slice(replacementIndex + replacementLength);
              clearCompletions();
              handleExecute(completedCommand);
            }
          } else {
            clearCompletions();
            handleExecute(currentInput);
          }
        }
        break;

      case 'ArrowUp':
      case 'ArrowDown':
        // Alt+Up leaves the input for the history blocks (Terminal.svelte), it is not recall.
        if (!showDropdown && !event.altKey) {
          // ↑ recalls from the first line of the input only, ↓ from the last. With text typed they search for
          // entries starting with it; with an empty line they are plain recall (command-history-keys.ts).
          const caret = inputElement?.selectionStart ?? 0;
          const line = inputElement?.value ?? desktopStore.inputBuffer;
          const outcome = historyKeys.handleKey(event, {
            caretOnFirstLine: !line.slice(0, caret).includes('\n'),
            caretOnLastLine: !line.slice(caret).includes('\n'),
          });
          if (outcome === 'handled') {
            event.preventDefault();
            clearCompletions();
          }
        }
        break;

      case 'ArrowLeft':
      case 'Home':
      case 'End':
        // Clear completions when moving cursor
        if (completions.length > 0) {
          clearCompletions();
        }
        break;

      case 'c':
        // cancel() says whether there was anything to stop, a command still waiting to start
        // included. Otherwise Ctrl+C copies a selection, or clears a typed line as a shell does.
        if (event.ctrlKey && desktopStore.cancel()) event.preventDefault();
        else if (event.ctrlKey && historyKeys.handleKey(event, {
          hasSelection: (inputElement?.selectionStart ?? 0) !== (inputElement?.selectionEnd ?? 0),
        }) === 'handled') {
          event.preventDefault();
          clearCompletions();
        }
        break;
    }
  }

  // Dropdown placement. Placement is a measurement, not a constant: it is taken when the
  // list opens and re-taken whenever the row could have moved. The arithmetic lives in
  // `resolveDropdownPlacement` so it can be tested without a layout.
  let dropdownPlacement = $state<'above' | 'below'>('above');
  let dropdownMaxHeight = $state(DEFAULT_PLACEMENT_LIMITS.maxHeight);

  /**
   * The row's edges within the box that clips what hangs off it. The terminal hides its
   * overflow, so room the window has but the terminal does not would be cut off; the window
   * is the fallback when the bar is mounted outside one.
   */
  function placementBounds(row: HTMLElement) {
    const rect = row.getBoundingClientRect();
    const clip = row.closest('.terminal')?.getBoundingClientRect();
    const top = Math.max(0, clip?.top ?? 0);
    const bottom = Math.min(window.innerHeight, clip?.bottom ?? window.innerHeight);
    return { top: rect.top - top, bottom: rect.bottom - top, viewportHeight: bottom - top };
  }

  function updateDropdownPlacement() {
    if (!rootElement) return;
    const resolved = resolveDropdownPlacement(placementBounds(rootElement));
    dropdownPlacement = resolved.placement;
    dropdownMaxHeight = resolved.maxHeight;
  }

  /** Measures now and again whenever the row could have moved; returns the teardown. */
  function trackPlacement(measure: () => void): () => void {
    measure();
    if (!rootElement) return () => {};
    window.addEventListener('resize', measure);
    // Capture phase: the row can be moved by any scrolling ancestor, not just the window.
    window.addEventListener('scroll', measure, true);
    // The input itself grows with wrapped lines, and panes resize without a window resize.
    const observer = new ResizeObserver(() => measure());
    observer.observe(rootElement);
    observer.observe(document.documentElement);
    return () => {
      window.removeEventListener('resize', measure);
      window.removeEventListener('scroll', measure, true);
      observer.disconnect();
    };
  }

  $effect(() => {
    // Re-measure while the list is open. Reading these here is what subscribes the effect;
    // the bar's position too, since moving it top/bottom resizes nothing.
    void settingsStore.inputPosition;
    if (!(showDropdown && completions.length > 1) && ghostCompletions.length <= 1) return;
    if (!rootElement) return;
    return trackPlacement(updateDropdownPlacement);
  });

  /**
   * How many characters fit in the bar. Which parts get a line of their own is decided by this alone, never by what they
   * hold: a line typed as `@machine …` changes the button's and the folder's text, and the bar may not change its height
   * under the typing. 0 until measured, and in a hidden desktop.
   */
  let barChars = $state(0);
  $effect(() => {
    const bar = rootElement;
    if (!bar) return;
    const observer = new ResizeObserver(() => {
      if (bar.clientWidth > 0) barChars = Math.floor(bar.clientWidth / (parseFloat(getComputedStyle(bar).fontSize) * 0.6));
    });
    observer.observe(bar);
    return () => observer.disconnect();
  });
  /** The machine and the folder on a line above the entry. */
  const stacked = $derived(barChars > 0 && barChars < 72);
  /** The machine and the folder each on a line of their own. */
  const stackedTwice = $derived(barChars > 0 && barChars < 40);
  /** What the machine button leaves out, so that the machine's name is whole: `once` first, then the shell. */
  const buttonLeavesOut = $derived(barChars === 0 || barChars >= 32 ? 'nothing' : barChars >= 27 ? 'once' : 'shell');

  function scrollSelectedIntoView() {
    tick().then(() => {
      const dropdown = document.querySelector('.completion-dropdown');
      const selected = dropdown?.querySelector('.completion-item.selected');
      selected?.scrollIntoView({ block: 'nearest' });
    });
  }

  /**
   * The submit whose program may be coming to the front. The field shows the FOREGROUND's text, and once the new
   * program is the foreground a key typed into the field (still on screen until its tile takes the place) was written
   * to the program's own empty buffer, which nothing reads: the hand-over takes the submitter's (center-focus
   * takeSubmitted). One key of every tile start was lost there. Such a key goes to the submitter's text instead.
   */
  let typingAhead: TypingAhead | null = null;

  /** Whether `value` is typing ahead into a program that just came to the front; if so it is kept for it. */
  function keptForNewProgram(target: HTMLTextAreaElement, value: string): boolean {
    const ahead = typingAhead;
    const front = desktopStore.activeForegroundProcess?.id;
    const verdict = typingAheadVerdict(ahead, {
      front, frontType: desktopStore.activeForegroundProcess?.type, frontInput: front ? desktopStore.inputOf(front) : '', desktopId, now: Date.now(), asked: centerFocus.userAskedSeq
    });
    if (verdict === 'spent') typingAhead = null;
    if (verdict !== 'submitter' || !ahead) return false;
    desktopStore.setInputOf(ahead.processId, desktopStore.inputOf(ahead.processId) + value);
    target.value = '';
    return true;
  }

  function handleInput(event: Event) {
    const target = event.target as HTMLTextAreaElement;
    const value = target.value;
    if (keptForNewProgram(target, value)) return;
    desktopStore.setInput(value);
    historyKeys.noteInput(value);
    syncOverlayScroll();

    // The list on screen no longer matches the input: make it inert at once, but leave it painted
    // until the reply for the new input lands (see ghostCompletions).
    if (!value.trim()) {
      clearCompletions();
    } else {
      const shown = showDropdown && completions.length > 1 ? completions : null;
      clearCompletions();
      if (shown) ghostCompletions = shown;
    }
    completionsAnswered = false;

    if (value.trim()) scheduleCommandHelp(); else clearCommandHelp();

    // Debounce completion requests for phantom text as you type
    if (debounceTimer) clearTimeout(debounceTimer);
    debounceTimer = setTimeout(() => {
      // Use current store value instead of stale closure
      if (desktopStore.inputBuffer.trim()) {
        requestCompletions();
      }
    }, 150);
  }

  function handleCompletionClick(index: number) {
    applyCompletion(index);
    inputElement?.focus();
  }

  function getCompletionIcon(resultType: string): string {
    switch (resultType) {
      case 'command': return '⌘';
      case 'providerItem': return '📄';
      case 'providerContainer': return '📁';
      case 'property': return '◇';
      case 'method': return 'ƒ';
      case 'parameterName': return '-';
      case 'parameterValue': return '=';
      case 'variable': return '$';
      case 'namespace': return '::';
      case 'type': return '◊';
      case 'keyword': return '⟡';
      case 'pipelineFilter': return '{?}';
      case 'pipelineProperty': return '.P';
      case 'pipelineSort': return '↕';
      case 'pipelineForEach': return '{%}';
      case 'history': return '↺';
      default: return '·';
    }
  }

  const bashMode = $derived(overlayManager.activeOverlay?.bashMode ?? false);
  const bashWarning = $derived(bashMode && !psBashLoaded);
  // The language the line is completed in: the console's shell on its CLI row (as runOnCliMachine runs it), else the toggle.
  const completeAsBash = $derived(isCli && cli ? consoleStore.shellOf(cli, bashMode) === 'ps-bash' : bashMode);
  let targetRef = $state<{ openDialog: () => void; retargetNumber: (n: number) => Promise<boolean> } | undefined>(undefined);
  let announcement = $state('');

  // The CLI's settings exist on its daemon from first sight, seeded with this desktop's old toggle (once).
  $effect(() => {
    const c = cli;
    if (!c || !isCli) return;
    const seed = overlayManager.activeOverlay?.bashMode ?? true;
    untrack(() => void consoleStore.ensure(c, seed));
  });

  // Ctrl+Alt+H / Ctrl+Alt+1…9 reach the active desktop's entry from anywhere (App.svelte → consoleUi).
  $effect(() => {
    if (!isCli || desktopStore.activeDesktopId !== desktopId) return;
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
    inputElement?.focus();
  }

  function toggleBashMode() {
    const overlay = overlayManager.activeOverlay;
    if (overlay) {
      overlay.bashMode = !overlay.bashMode;
    }
    inputElement?.focus();
  }

  // Expose focus method for external callers
  export function focus() {
    inputElement?.focus();
  }

  /** Runs `line` as if typed and submitted here: a block's Rerun goes the same way as Enter (`enhance`: handleExecute). */
  export function runLine(line: string, enhance: EnhanceKey | null) {
    if (!line.trim() || holdWhileLinkDown(line)) return;
    inputElement?.focus();
    // A line being typed is not the user's to lose to a Rerun, nor the rerun's program's to get.
    void handleExecute(line, enhance, desktopStore.inputBuffer ? submitTarget(true) : null);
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
    : getPlaceholder(desktopStore.isSessionReady, desktopStore.connectionStatus, desktopStore.activeExecutionIds.length, desktopStore.foregroundKind, linkDown));
  /** In a narrow bar only the first of its words fit: "Running...", not "Running... (ty…". A lost link is said whole above it. */
  const drawnPlaceholder = $derived(placeholder === LINK_DOWN_PLACEHOLDER ? 'Reconnecting...' : stackedTwice ? placeholder.replace(/ \(.*\)$/, '') : placeholder);
</script>

<!-- A host that needs setup shows its card in the output area (Terminal.svelte); the bar is tinted meanwhile. -->
<div class="command-input" class:at-top={settingsStore.inputPosition === 'top'} class:command-failed={!!lastFailure} class:connect-failed={!!connectFailure} class:busy={!!busy} class:launch-asking={!!launchConfirm} class:searching={!!searchView} class:stacked class:stacked-twice={stackedTwice} bind:this={rootElement} data-ready={desktopStore.activeSessionId ? '' : undefined} data-command-failed={lastFailure ? lastFailure.kind : undefined}>
  {#if lastFailure}
    <!-- Not colour alone: an icon with a spoken label, and words saying what failed (and for a cd, where the shell is). -->
    <div class="failed-row">
    <button type="button" class="failed-line" data-testid="command-failed" data-failure-kind={lastFailure.kind}
      title={lastFailure.kind === 'folder-change' ? lastFailure.cwd : 'Show the failed command'}
      onclick={showFailedBlock}>
      <svg class="failed-icon" role="img" aria-label="Warning" viewBox="0 0 16 16" width="14" height="14">
        <path d="M8 1.5 15 14.5H1z" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" />
        <path d="M8 6v4" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
        <circle cx="8" cy="12.25" r="0.9" fill="currentColor" />
      </svg>
      <span class="failed-text" role="status">{lastFailureText}</span>
    </button>
    <button type="button" class="failed-clear" data-testid="command-failed-clear" aria-label="Clear this error" aria-keyshortcuts="Escape"
      title={`Clear this error (${clearErrorKey}). The command and its output stay.`}
      onmousedown={(e) => e.preventDefault()}
      onclick={() => { clearFailure(); if (!inputMode.touch) inputElement?.focus(); }}>
      <svg viewBox="0 0 10 10" width="10" height="10" aria-hidden="true"><path d="M2 2l6 6M8 2l-6 6" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" /></svg>
    </button>
    </div>
  {/if}
  {#if launchConfirm}
    <!-- The daemon's question before a program starts right after a failed folder change (LaunchAfterFailedCd). -->
    <div class="launch-confirm" role="alertdialog" aria-labelledby="launch-confirm-text" data-testid="launch-confirm"
      data-execution-id={launchConfirm.executionId}>
      <span class="launch-confirm-text" id="launch-confirm-text" title={launchConfirm.cwd}>{launchConfirmWords}</span>
      <button type="button" class="launch-confirm-start" data-testid="launch-confirm-start"
        title="Start it here (Enter)" onclick={startLaunch}>Start here</button>
      <button type="button" class="launch-confirm-cancel" data-testid="launch-confirm-cancel"
        title="Do not start it (Esc)" onclick={cancelLaunch}
        onkeydown={(e) => { if (e.key === 'Escape') { e.preventDefault(); cancelLaunch(); } }}>Cancel</button>
    </div>
  {/if}
  {#if linkNoteShown}
    <!-- In the bar itself: nothing goes between the output and the command bar. -->
    <div class="link-line">
      <span class="link-note" role="status" data-testid="link-note">{!linkDown
        ? 'BeagleTerm is back. This has not run.'
        : heldShown ? 'Not run. Kept here while BeagleTerm reconnects.' : 'Reconnecting. Commands will not run yet.'}</span>
      {#if !linkDown}
        <button type="button" class="connect-retry" data-testid="link-run-again" onmousedown={(e) => e.preventDefault()}
          onclick={() => { const line = heldLine; if (line) void handleExecute(line); }}>Run</button>
      {/if}
    </div>
  {/if}
  <div class="bar-context">
  {#if isCli && !consoleStore.isUnsupported(cli?.id)}
    <ConsoleTarget
      bind:this={targetRef}
      {cli}
      {oneShot}
      {unknownOneShot}
      fallbackBash={bashMode}
      {psBashLoaded}
      {psBashError}
      entryAtTop={settingsStore.inputPosition === 'top'}
      leaveOut={buttonLeavesOut}
      onApplied={onTargetApplied}
      onToggleBash={toggleBashMode}
      onConnectOther={() => consoleUi.connectOther()}
      onClosed={() => inputElement?.focus()}
    />
  {:else}
  <button
    class="mode-toggle"
    class:bash-active={bashMode}
    class:bash-warning={bashWarning}
    onclick={toggleBashMode}
    title={bashWarning ? `PsBash module failed to load: ${psBashError ?? 'unknown error'}` : bashMode ? 'Bash mode ON — click to switch to pure PowerShell' : 'PowerShell mode — click to enable bash transpilation'}
  >
    {bashMode ? 'bash' : 'PS'}
  </button>
  {/if}
  <div class="place">
  {#if targetWithoutShell}
    <span class="prompt-cwd" data-testid="prompt-cwd">{targetWithoutShell}</span>
  {:else if desktopStore.isSessionReady || !desktopStore.connectionStatus}
    {#if shellDiffers}
      <span class="prompt-shell-wrap">
        <button type="button" class="prompt-shell" data-testid="prompt-shell" bind:this={shellLabelEl}
          aria-haspopup="dialog" aria-expanded={shellCardOpen}
          aria-label={`shell: next command runs in ${promptCwd ?? promptRawCwd}; ${runningName} works in ${runningPlaceText}`}
          onpointerdown={(e) => e.stopPropagation()}
          onclick={(e) => { e.stopPropagation(); shellCardOpen = !shellCardOpen; }}>shell</button>
        {#if shellCardOpen}
          <span class="shell-card" role="dialog" aria-label="Where the shell and the running program are" data-testid="prompt-shell-card">
            <span class="row"><span class="k">Next command runs in</span> <span class="v" title={promptRawCwd}>{promptCwd ?? promptRawCwd}</span></span>
            <span class="row"><span class="k">{runningName} works in</span> <span class="v" title={runningPlace?.cwd ?? undefined}>{runningPlaceText}</span></span>
          </span>
        {/if}
      </span>
    {/if}
    {#if promptCwd}
      <span class="prompt-cwd" data-testid="prompt-cwd" title={promptRawCwd}
        >{#if promptFolder.lead}<span class="cwd-lead" class:short={promptFolder.lead.length < 3}>{promptFolder.lead}</span>{/if}<span
          class="cwd-name">{promptFolder.name}</span></span>
    {/if}
    {#if promptGitBranch}
      <span class="prompt-git" title={`git branch ${promptGitBranch}`}>&#x2387; {promptGitBranch}</span>
    {/if}
  {/if}
  </div>
  </div>
  <span class="sr-only" aria-live="polite" data-testid="console-announce">{announcement}</span>
  {#if entryQuestion}
    <div class="entry-question" role="alert" data-testid="console-entry-question">
      <span>{entryQuestion.text}</span>
      {#each entryQuestion.actions as a (a.label)}
        <button type="button" onclick={a.run}>{a.label}</button>
      {/each}
    </div>
  {/if}
  <div class="bar-entry">
  {#if !targetWithoutShell && !desktopStore.isSessionReady && desktopStore.connectionStatus}
    <span class="prompt connecting-prompt" title={desktopStore.connectionStatus}>
      <span class="connecting-spinner" aria-hidden="true"></span>
    </span>
  {:else}
    <span class="prompt" aria-hidden="true">❯</span>
  {/if}
  {#if searchView}
    <!-- bash's (reverse-i-search)`query': the match itself is on the line. -->
    <span class="reverse-search" class:failed={searchView.failed} data-testid="reverse-search" role="status" aria-live="polite" title={searchView.query}>
      {#if stacked}{searchView.failed ? 'no match' : 'search'}{:else}{searchView.failed ? '(failed reverse-i-search)' : '(reverse-i-search)'}{/if}`<span class="rs-query" data-testid="reverse-search-query">{searchView.query}</span>':
    </span>
  {/if}
  <div
    class="input-wrapper"
    title={focusHintShown ? `${terminalHasKeyboard ? 'The terminal has the keyboard. Release it to the command input' : 'Focus command input'} (${hintCombo})` : undefined}
  >
    <div class="input-overlay" aria-hidden="true" bind:this={overlayElement}>
      <span class="input-mirror">{desktopStore.inputBuffer}</span>{#if machineGhost}<span class="phantom-text" data-testid="machine-ghost">{machineGhost}</span>{:else if phantomText}<span class="phantom-text">{phantomText}</span>{/if}
    </div>
    {#if desktopStore.isSessionReady && !desktopStore.inputBuffer}
      <span class="entry-placeholder" aria-hidden="true" data-testid="entry-placeholder">{drawnPlaceholder}</span>
    {/if}
    <textarea
      bind:this={inputElement}
      class="input"
      rows="1"
      value={desktopStore.inputBuffer}
      use:tabArrival={tab}
      oninput={handleInput}
      onpaste={(e) => {
        const text = e.clipboardData?.getData('text/plain') ?? '';
        if (text && historyKeys.pasteIntoSearch(text)) e.preventDefault();
      }}
      onscroll={syncOverlayScroll}
      onkeydown={handleKeyDown}
      onmouseup={syncPhantomToCaret}
      onkeyup={handleKeyUp}
      onfocus={() => {
        inputFocused = true;
        if (blurTimer) { clearTimeout(blurTimer); blurTimer = null; }
      }}
      onblur={() => {
        inputFocused = false;
        if (blurTimer) clearTimeout(blurTimer);
        blurTimer = setTimeout(() => {
          blurTimer = null;
          if (!inputFocused) showDropdown = false;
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
    {#if !busy && inputFocused && !desktopStore.inputBuffer && desktopStore.isSessionReady && !linkNoteShown}
      <!-- Idle hint: what the keyboard can do from an empty prompt. Gone as soon as you type, or the focus leaves the
           input: Tab passes it, or it would vanish with the focus on it. F1 does the same. -->
      <button type="button" class="focus-hint idle-hint" tabindex="-1" data-no-tab title="Open the keyboard help (F1)"
        onclick={() => window.dispatchEvent(new CustomEvent('beagle:open-help'))}>
        <kbd>Alt+↑</kbd><span class="focus-hint-label">history</span>
        <kbd>F1</kbd><span class="focus-hint-label">help</span>
        {#if assistOn(assistTips)}<kbd>Ctrl+Shift+F</kbd><span class="focus-hint-label">form</span>{/if}
      </button>
    {/if}
    {#if enhancedHint && !linkNoteShown}
      <!-- What this line opens, and the key for the other. Never in the way: a click goes to the input beneath. -->
      <div class="focus-hint enhanced-hint" data-testid="enhanced-hint" role="status">
        <kbd>Enter</kbd><span class="focus-hint-label">{enhancedHint.enter}</span>
        {#if enhancedHint.other}<kbd class="other">{alternateKey}</kbd><span class="focus-hint-label other">{enhancedHint.other}</span>{/if}
      </div>
    {:else if hints.length > 0 && !linkNoteShown}
      <!-- Parameter hints: the ones still needed first. A click adds it to the line. -->
      <div class="focus-hint param-hints" data-testid="parameter-hints">
        {#each hints as h (h.name)}
          <button type="button" class="param-hint" class:needed={h.mandatory} onmousedown={(e) => e.preventDefault()}
            onclick={() => addParameter(h.name)} title={h.mandatory ? `Needed: -${h.name} <${h.type}>` : `-${h.name} <${h.type}>`}>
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

  {#if helpVisible && commandHelp}
    <CommandHelpPopup
      help={commandHelp}
      mode={helpMode(commandHelp) ?? 'command'}
      placement={helpPlacement}
      maxHeight={helpMaxHeight}
      onDismiss={dismissCommandHelp}
      onForm={openForm}
    />
  {/if}

  {#if (showDropdown && completions.length > 1) || ghostCompletions.length > 1}
    {@const live = showDropdown && completions.length > 1}
    {@const grouped = groupCompletions(live ? completions : ghostCompletions)}
    <div
      class="completion-dropdown"
      class:ghost={!live}
      aria-busy={!live}
      class:placement-below={dropdownPlacement === 'below'}
      style:max-height="{dropdownMaxHeight}px"
      role="listbox"
    >
      {#if grouped.frecencyGroup}
        <div class="completion-group-header" data-testid="completion-frecency-header">
          <span class="group-type-badge frecency-badge">★</span>
          <span class="group-label">frequent places</span>
        </div>
        {#each grouped.frecencyGroup.items as { item, globalIndex }}
          <button
            type="button"
            class="completion-item frecency-completion"
            class:selected={globalIndex === selectedIndex}
            role="option"
            aria-selected={globalIndex === selectedIndex}
            title={item.toolTip || ''}
            data-testid="completion-frecency-item"
            onclick={() => handleCompletionClick(globalIndex)}
            onmouseenter={() => { selectedIndex = globalIndex; updatePhantomText(); }}
          >
            <span class="completion-icon">★</span>
            <span class="completion-text">{item.listItemText}</span>
            <span class="completion-type">frecent</span>
          </button>
        {/each}
        {#if grouped.smartGroup || grouped.historyGroup || grouped.nativeItems.length > 0}
          <div class="completion-separator"></div>
        {/if}
      {/if}
      {#if grouped.smartGroup}
        <div class="completion-group-header">
          <span class="group-type-badge">{grouped.smartGroup.typeName}</span>
          <span class="group-label">{grouped.smartGroup.kindLabel}</span>
        </div>
        {#each grouped.smartGroup.items as { item, globalIndex }}
          <button
            type="button"
            class="completion-item smart-completion"
            class:selected={globalIndex === selectedIndex}
            role="option"
            aria-selected={globalIndex === selectedIndex}
            title={item.toolTip || ''}
            onclick={() => handleCompletionClick(globalIndex)}
            onmouseenter={() => { selectedIndex = globalIndex; updatePhantomText(); }}
          >
            <span class="completion-icon smart-icon">{getCompletionIcon(item.resultType)}</span>
            <span class="completion-text">{item.listItemText}</span>
            <span class="completion-type">{item.sourceTypeName || item.resultType}</span>
          </button>
        {/each}
        {#if grouped.historyGroup || grouped.nativeItems.length > 0}
          <div class="completion-separator"></div>
        {/if}
      {/if}
      {#if grouped.historyGroup}
        <div class="completion-group-header">
          <span class="group-type-badge history-badge">↺</span>
          <span class="group-label">history</span>
        </div>
        {#each grouped.historyGroup.items as { item, globalIndex }}
          <button
            type="button"
            class="completion-item history-completion"
            class:selected={globalIndex === selectedIndex}
            role="option"
            aria-selected={globalIndex === selectedIndex}
            title={item.toolTip || ''}
            onclick={() => handleCompletionClick(globalIndex)}
            onmouseenter={() => { selectedIndex = globalIndex; updatePhantomText(); }}
          >
            <span class="completion-icon history-icon">↺</span>
            <span class="completion-text">{item.listItemText}</span>
            <span class="completion-type">history</span>
          </button>
        {/each}
        {#if grouped.nativeItems.length > 0}
          <div class="completion-separator"></div>
        {/if}
      {/if}
      {#each grouped.nativeItems as { item, globalIndex }}
        <button
          type="button"
          class="completion-item"
          class:selected={globalIndex === selectedIndex}
          role="option"
          aria-selected={globalIndex === selectedIndex}
          title={item.toolTip || ''}
          onclick={() => handleCompletionClick(globalIndex)}
          onmouseenter={() => { selectedIndex = globalIndex; updatePhantomText(); }}
        >
          <span class="completion-icon">{getCompletionIcon(item.resultType)}</span>
          <span class="completion-text">{item.listItemText}</span>
          <span class="completion-type">{item.resultType}</span>
        </button>
      {/each}
    </div>
  {/if}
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
  .place {
    display: flex;
    align-items: flex-start;
    gap: var(--spacing-sm);
    min-width: 0;
    max-width: 100%;
  }
  /* Three times the folder's share comes off the branch: the folder is the project's name. */
  .command-input.stacked-twice .prompt-git { flex-shrink: 3; min-width: 2.5em; }
  /* Its line stays while the folder of a machine named in the line is not known yet. */
  .command-input.stacked-twice .place { min-height: calc(1.4 * 0.9em + var(--spacing-xs)); }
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
  .failed-row { flex-basis: 100%; display: flex; align-items: center; gap: 6px; min-width: 0; }
  .failed-clear {
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 22px;
    height: 22px;
    margin: -2px 0;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: none;
    color: var(--fg-secondary);
    cursor: pointer;
  }
  .failed-clear:hover { background: var(--bg-hover); color: var(--text-primary); }
  .failed-clear:focus-visible { outline: 1px solid var(--intent-warning); outline-offset: 0; }
  @media (pointer: coarse) { .failed-clear { width: 44px; height: 44px; margin: -6px 0; } }
  :global([data-input-mode='touch']) .failed-clear { width: 44px; height: 44px; margin: -6px 0; }
  .failed-line {
    flex: 0 1 auto;
    margin-right: auto;
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    padding: 0;
    border: 0;
    background: none;
    color: var(--text-primary);
    font: inherit;
    font-size: 0.85em;
    line-height: 1.4;
    text-align: left;
    cursor: pointer;
  }
  .failed-line:hover .failed-text { text-decoration: underline; }
  .failed-line:focus-visible { outline: 1px solid var(--intent-warning); outline-offset: 2px; }
  .failed-icon { flex-shrink: 0; color: var(--intent-warning); }
  /* The launch question sits on its own line above the prompt, like the failed line, with Start as the default. */
  .launch-confirm {
    flex-basis: 100%;
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    font-size: 0.85em;
    line-height: 1.4;
    color: var(--text-primary);
  }
  .launch-confirm-text {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
  }
  .launch-confirm button {
    flex-shrink: 0;
    padding: 1px 10px;
    border-radius: 4px;
    border: 1px solid var(--border-strong);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  /* Very narrow: the question has a line of its own above its buttons, which go under each other when they must. */
  .stacked-twice .launch-confirm { flex-wrap: wrap; }
  .stacked-twice .launch-confirm-text { flex-basis: 100%; }
  .launch-confirm button:hover { background: var(--surface-hover); }
  .launch-confirm button:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  .launch-confirm .launch-confirm-start {
    border-color: var(--intent-warning);
    font-weight: 600;
  }
  .failed-text {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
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

  /* cwd + git branch are part of the prompt: per-session context shown inline
     before the `$`, truncated so a deep path never crowds out the input. */
  /* Dim and lowercase, but readable (4.5:1): it is shown exactly when the two directories differ. */
  .prompt-shell-wrap {
    position: relative;
    display: inline-flex;
    flex-shrink: 0;
  }
  .shell-card {
    position: absolute;
    bottom: calc(100% + 4px);
    left: 0;
    z-index: 30;
    display: flex;
    flex-direction: column;
    gap: 4px;
    min-width: 260px;
    max-width: min(560px, 80vw);
    padding: 8px 10px;
    border: 1px solid var(--border-color, #444);
    border-radius: 6px;
    background: var(--bg-elevated, var(--bg-primary));
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.35);
    font-size: calc(12 * var(--px));
    white-space: nowrap;
  }
  .shell-card .row { display: flex; gap: 6px; min-width: 0; }
  .shell-card .k { color: var(--fg-secondary); flex-shrink: 0; }
  .shell-card .v { color: var(--fg-primary); font-family: var(--font-mono); white-space: normal; overflow-wrap: anywhere; }
  .prompt-shell {
    border: 0;
    background: none;
    font-family: inherit;
    cursor: pointer;
    color: var(--fg-muted);
    font-size: 0.8em;
    text-transform: lowercase;
    letter-spacing: 0.02em;
    white-space: nowrap;
    padding-top: var(--spacing-xs);
    line-height: 1.6;
    flex-shrink: 0;
  }

  .prompt-cwd {
    color: var(--accent-blue);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
    max-width: 32ch;
    font-size: 0.9em;
    padding-top: var(--spacing-xs);
    line-height: 1.4;
  }
  /* A known folder: what leads to it is cut before its own name, which is the project's. */
  .prompt-cwd:has(.cwd-name) { display: flex; }
  .cwd-lead, .cwd-name { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .cwd-lead { flex: 0 1000 auto; min-width: 1em; }
  .cwd-lead.short { flex-shrink: 0; min-width: 0; }
  .cwd-name { flex: 0 1 auto; min-width: 0; }

  .prompt-git {
    color: var(--accent-orange);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
    font-size: 0.9em;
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

  .mode-toggle {
    padding: 1px 4px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background-color: transparent;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.7em;
    cursor: pointer;
    white-space: nowrap;
    line-height: 1.4;
    margin-top: var(--spacing-xs);
    transition: color 0.15s ease, border-color 0.15s ease;
  }

  .mode-toggle:hover {
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .mode-toggle.bash-active {
    color: var(--accent-orange);
    border-color: var(--accent-orange);
  }

  .mode-toggle.bash-warning {
    color: var(--intent-error);
    border-color: var(--intent-error);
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

  .completion-dropdown {
    position: absolute;
    bottom: 100%;
    left: 0;
    right: 0;
    overflow-y: auto;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 -4px 12px var(--scrim-overlay);
    z-index: 100;
    margin-bottom: 4px;
  }

  /* Flipped: the input row is near the top of the window, so the list hangs below it.
     The shadow flips with it — a shadow cast upward under a list that opens downward
     reads as the panel belonging to whatever is above it. */
  /* The previous list, held on screen until the reply for the new input arrives. Not interactive. */
  .completion-dropdown.ghost {
    pointer-events: none;
  }

  .completion-dropdown.placement-below {
    bottom: auto;
    top: 100%;
    margin-bottom: 0;
    margin-top: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
  }

  .completion-item {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    width: 100%;
    text-align: left;
    background: transparent;
    border: none;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.9);
    cursor: pointer;
    transition: background-color 0.1s;
  }

  .completion-item:hover,
  .completion-item.selected {
    background-color: var(--bg-secondary);
  }

  .completion-icon {
    width: 1.5em;
    text-align: center;
    color: var(--accent-blue);
    flex-shrink: 0;
  }

  .completion-text {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .completion-type {
    color: var(--fg-muted);
    font-size: 0.8em;
    flex-shrink: 0;
  }

  /* Smart pipeline completion styles */
  .completion-group-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-blue) 8%, var(--bg-primary));
    border-bottom: 1px solid var(--border-color);
    position: sticky;
    top: 0;
    z-index: 1;
  }

  .group-type-badge {
    font-size: 0.75em;
    font-weight: 600;
    color: var(--accent-blue);
    background: color-mix(in srgb, var(--accent-blue) 15%, var(--bg-secondary));
    padding: 1px 6px;
    border-radius: 3px;
    font-family: var(--font-mono);
  }

  .group-label {
    font-size: 0.75em;
    color: var(--fg-muted);
  }

  .smart-completion {
    border-left: 2px solid var(--accent-blue);
  }

  .smart-completion .completion-icon,
  .smart-icon {
    color: var(--accent-cyan);
  }

  .smart-completion .completion-type {
    color: var(--accent-blue);
    opacity: 0.8;
  }

  /* History completion styles */
  .history-completion {
    border-left: 2px solid var(--intent-warning);
  }

  .history-icon {
    color: var(--intent-warning);
  }

  .history-badge {
    color: var(--intent-warning);
    background: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
  }

  .frecency-badge {
    color: var(--accent-blue);
    background: color-mix(in srgb, var(--accent-blue) 15%, var(--bg-secondary));
  }

  .history-completion .completion-type {
    color: var(--intent-warning);
    opacity: 0.8;
  }

  .completion-separator {
    height: 1px;
    background-color: var(--border-color);
    margin: 2px 0;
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
