<script lang="ts">
  import OutputBlock from './OutputBlock.svelte';
  import { commandForm } from '$lib/stores/command-form.svelte';
  import { assistOn, assistHoverHelp, assistResultActions } from '$lib/stores/assist-preferences.svelte';
  import HelpCard from './assist/HelpCard.svelte';
  import ExplainPanel from './assist/ExplainPanel.svelte';
  import PipelineXray from './object-grid/PipelineXray.svelte';
  import ObjectResult from './object-grid/ObjectResult.svelte';
  import TypingNote from './TypingNote.svelte';
  import InlinePtyTerminal from './InlinePtyTerminal.svelte';
  import ConsolePrompt from './ConsolePrompt.svelte';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import RunAgain from './RunAgain.svelte';
  import ConnectFailedActs from './ConnectFailedActs.svelte';
  import SlotStartAgain from './SlotStartAgain.svelte';
  import type { SpawnedLaunch } from '$lib/stores/launch';
  import type { Execution } from '$lib/types';
  import { tick, type Snippet } from 'svelte';
  import { stopControlFor, stopControlLabel } from '$lib/utils/execution-stop';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { hostLabelOf, hostTitleOf } from '$lib/utils/host-name';
  import { remoteTargetOf } from '$lib/utils/remote-terminal-command';
  import { hostWorthShowing } from '$lib/utils/card-identity';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { titleWorthShowing } from '$lib/utils/terminal-context';
  import { groupOutputs } from './output-groups';
  import { checksStore } from '$lib/stores/checks.svelte';
  import { countsLabel } from '$lib/utils/checks';
  import { causeWords, outcomeTone } from '$lib/utils/run-outcome';
  import { openChecksPanel } from '$lib/utils/checks-open';
  import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
  import { terminalPlaceOf } from '$lib/stores/process-identity';
  import PlaceCwd from './PlaceCwd.svelte';
  import TileHeader from './TileHeader.svelte';
  import { moveInto, paneHeaderSlots } from '$lib/stores/pane-header-slots.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { portal } from '$lib/actions/portal';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { copyText } from '$lib/utils/terminal-copy';
  import { machineLabel, tileState } from '$lib/utils/tile-header';
  import { agentTitleFacts, formatTileTitle, programFirst, programOf, tileTitleLabel } from '$lib/utils/tile-title';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { unreadTyping } from '$lib/stores/unread-typing.svelte';
  import { briefInArgs } from '$lib/utils/project-brief';
  import ProjectBriefLine from './ProjectBrief.svelte';
  import { FEED_ENDED_LABEL, READONLY_KEY_HINT, READONLY_LABEL } from '$lib/utils/readonly-terminal';

  let copyLabel = $state('Copy');

  interface Props {
    execution: Execution;
    isFullscreen: boolean;
    refreshToken?: number;
    onToggleFullscreen?: () => void;
    onPtyFocus?: () => void;
    onPtyBlur?: () => void;
    onPtySessionCreated?: (executionId: string, sessionId: string, launch?: SpawnedLaunch) => void;
    onPtySessionExited?: (executionId: string, exitCode: number | null, sessionId?: string) => void;
    /**
     * Server-side id of this execution's inline PTY if it has already been spawned and is still
     * running — supplied by Terminal.svelte, which outlives this block. A remount (foreground tab
     * switch) then re-attaches to that session instead of spawning a second process.
     */
    liveSessionId?: string;
    /**
     * The block's Stop / Dismiss control (desktopStore.stopExecution). Shown on every block that
     * has not ended — running, queued, or waiting for a reply that may never come — so nothing can
     * sit at "Running..." with nothing to click.
     */
    onStop?: () => void;
    /** Run this finished block's line again, as if typed (Terminal.svelte owns how). Absent: no Rerun. */
    onRerun?: () => void;
    /** On a block that ran an enhanced view (`execution.enhanced`): run the standard command as typed. */
    onRunStandard?: () => void;
    /** Remove this finished block and its output for good (desktopStore.clearFinishedOutput). Absent: no Clear. */
    onClear?: () => void;
    /**
     * Docks this block's terminal to the right rail (desktopStore.dockTerminal). Offered on a
     * terminal that is running — the taskbar's menu only reaches desktop processes, and an inline
     * terminal is not one, so this was the terminal nothing could dock.
     */
    onDock?: () => void;
    /**
     * Blocks of this pane the full-screen view covers that need the user (hidden-attention.ts).
     * Shown on the header while full screen; pressing it leaves full screen to show them.
     */
    hiddenAttention?: number;
    /**
     * The terminal's placement controls (PaneControls): Move / Dock — and, for a tile, back into the
     * main panel — for a PTY tile's block and for an inline terminal in a shell's transcript alike,
     * drawn in the header in place of the block's own Dock button.
     */
    placementControls?: Snippet<[ContextMenuItem[]]>;
    /**
     * The × that closes the process this block is the terminal of (a tile's PaneCloseButton), last
     * on the header. Shown while the terminal runs; an ended tile's Close is the pane's own bar.
     */
    closeControl?: Snippet;
    /**
     * The tile process whose pane may borrow this block's header for its tab row (pane-header-slots): while the
     * pane has tabs, this header IS its CLI tab, so the command has one header and one name.
     */
    headerHost?: string | null;
    /** A panel of this block's process is a tile of its own: the header names the program first (pane-tabs). */
    besidePanels?: boolean;
    /**
     * What is left to do with the process once this block's program has ended — an exited tile's
     * Resume and Dismiss (EndedTileActions) — last on the header in place of the ×. Nothing to place:
     * an ended block gets no drag or split.
     */
    endedControls?: Snippet;
    /**
     * The block's whole header is its process's handle (a terminal tile's): a press that moves past
     * the drag slop picks the tile up (process-drag.svelte.ts) — onto another pane, the dock or a
     * desktop — the way a Visual Studio tool window is dragged by its title bar. A press on a
     * control in the header stays that control's; a click stays a click.
     */
    onHeaderDrag?: (e: PointerEvent, header: HTMLElement) => void;
    /**
     * The block is the live terminal of a pane in a desktop's pane layout: it fills the pane edge to
     * edge, as a full-screen block fills the terminal area, with no Fullscreen toggle of its own.
     */
    fillsPane?: boolean;
    /**
     * The agent detail view (terminal/agent-blocks.svelte.ts): the block is its pane's agent terminal, as wide and as tall as
     * what the pane's carousel leaves, in its place in the transcript (which scrolls past it). Unlike `fillsPane` it keeps Fullscreen, which still covers the whole view.
     */
    stretched?: boolean;
    /** Switches an agent terminal between stretched and the standard block size; absent for any other block. */
    onToggleStretch?: () => void;
    /** The terminal is all its pane shows and there is output above it: scrolls the pane up to that. */
    onShowEarlier?: () => void;
    /** The terminal fills the pane with its first row right under the header: no fade goes over that row. */
    firstRowShown?: boolean;
    /** Its pane has the focus: the header's focus treatment (one step lighter, a heavier name, a neutral rule). */
    focused?: boolean;
    /** The desktop's home machine (Decision 3): the machine slot is plain text there, a chip anywhere else. */
    homeHost?: string | null;
    /** The header is its pane's only header (a terminal tile in a split): it keeps the pane title's test id. */
    headerTestId?: string;
    /** The pane's unread-mail mark, drawn after the name when this header is the pane's. */
    mail?: Snippet;
    /** The desktop and process the place card's "Open folder in panel" opens on and reads through. */
    desktopId?: string | null;
    ownerProcessId?: string | null;
    /**
     * Drawn in a shell's transcript (its owner is a console pane, not a terminal tile): a terminal block is then a
     * container of its own NESTED in the shell's frame — an inset card with its own header bar — so the CLI wrapper
     * and the terminal running in it read as two things, never one.
     */
    inShell?: boolean;
    /**
     * The CLI's list (docs/features/cli.md, Decision 2): the rule says this finished row is collapsed (a newer
     * command has started). The user's own toggle wins and is reported with `onUserToggle`.
     */
    autoCollapsed?: boolean;
    onUserToggle?: (open: boolean) => void;
    /** The machine it ran on, shown in a fixed column when the CLI has two or more machines. */
    rowMachine?: string | null;
    /** Collapsed: the last output line, faint; a failure's last three lines stay in view. */
    lastLine?: string;
    failureTail?: string[];
    /** While other live items exist, a running command's tail is capped at this many lines, in a box of fixed height. */
    capLines?: number;
    /** An inline terminal that needs you: amber bar and outline, never collapsed while it does. */
    needsYou?: boolean;
    /** The console's card size for its inline terminal (InlinePtyTerminal `cardSize`); null leaves it as tall as it is. */
    cardSize?: { size: 'focus' | 'glance'; focusPx: number } | null;
    /** The user sized the inline terminal themselves (dragged its edge). */
    onCardUserSized?: () => void;
  }

  let {
    execution, isFullscreen, refreshToken = 0,
    onToggleFullscreen, onPtyFocus, onPtyBlur,
    onPtySessionCreated, onPtySessionExited, liveSessionId, onStop, onRerun, onRunStandard, onClear, onDock, placementControls, closeControl, headerHost = null, besidePanels = false, endedControls, onHeaderDrag, fillsPane = false, hiddenAttention = 0,
    stretched = false, onToggleStretch, onShowEarlier, firstRowShown = false,
    focused = false, homeHost = null, headerTestId, mail, desktopId = null, ownerProcessId = null,
    inShell = false,
    autoCollapsed = false, onUserToggle, rowMachine = null, lastLine = '', failureTail = [], capLines = 0, needsYou = false,
    cardSize = null, onCardUserSized
  }: Props = $props();

  // Drawn full size: the user's Fullscreen, a pane the block fills, or an agent terminal stretched to its pane.
  const filled = $derived(isFullscreen || fillsPane || stretched);

  let collapsed = $state(false);
  // `Show all N lines` lifts the running box's cap for this block.
  let capLifted = $state(false);
  const capped = $derived(capLines > 0 && !capLifted && !execution.endTime && !hasPtyEarly());
  function hasPtyEarly(): boolean { return execution.outputs.some((o) => o.type === 'pty'); }
  // The list's rule collapses a finished row until the user opens or closes it themselves.
  let userToggled = $state(false);
  $effect(() => {
    const auto = autoCollapsed;
    // Typing its program never read is offered inside the block: a folded one would hide it.
    if (!userToggled) collapsed = auto && !needsYou && !unreadTyping.lineOf(execution.id);
  });

  // Read off the execution, so it survives a desktop switch (no-dom-state rule).
  const stopControl = $derived(onStop ? stopControlFor(execution) : null);

  const hasPty = $derived(execution.outputs.some(o => o.type === 'pty'));

  // The build/test/lint run the daemon recognised in this terminal, if any (docs/features/checks.md).
  const check = $derived(hasPty ? checksStore.forBlock(execution.id, liveSessionId) : undefined);

  /**
   * Where a terminal block runs and what it is doing, for its header: the host (every kind alike —
   * "local" included, so the header reads the same on every transport), the directory (the one the
   * program last reported over OSC 7 / 9;9, else the one it was started in, home collapsed by the
   * session's own platform rules) and the program's title when it says more than the command does.
   * All read off the execution, so a dock, a remount or a desktop switch shows the same thing.
   */
  /** The hosts the window's sessions are on: what a header's host chip is weighed against. */
  function otherHostKeys(): string[] {
    const keys: string[] = [];
    for (const m of sessionManagerStore.sessionManagers?.values?.() ?? []) {
      const k = managerConnectionKey(m);
      if (k) keys.push(k);
    }
    return keys;
  }

  const ptyContext = $derived.by(() => {
    const found = execution.outputs.find(o => o.type === 'pty');
    const pty = found?.type === 'pty' ? found : undefined;
    // A tombstone (a terminal lost with its daemon) has no terminal left, but its record says where
    // it ran (createLostSessionExecution): the header shows that as the live block's did.
    if (!pty && !execution.lostSessionId) return null;
    const smId = pty?.sessionManagerId ?? execution.sessionManagerId ?? '';
    const sm = sessionManagerStore.getSessionManager(smId);
    // The terminal's place by the one accessor (terminalPlaceOf: the daemon's order — the running program's own
    // directory first, unknown behind ssh), with what the page recorded as where it started for an older daemon.
    const place = terminalPlaceOf(ptyProcessId, {
      startCwd: execution.renderState?.cwd ?? pty?.cwd ?? null,
      ended: !!execution.endTime,
      sessionManagerId: smId
    });
    const rawCwd = place.cwd ?? undefined;
    const cwd = rawCwd
      ? collapseHome(rawCwd, sm?.env?.home, isCaseInsensitivePlatform(sm?.env?.platform)) || rawCwd
      : undefined;
    // The host by THE host-name rule: its alias (`buildhost2`), else the computer's name, never the address the
    // connection was made with; the address and the system's name are in the tooltip.
    const key = sm ? managerConnectionKey(sm) : undefined;
    // Named only when it tells the user something (docs/design/terminal-names.md, Decision 3): not on this computer,
    // and not when every session the window holds is on this one host — then the alias, never the system's name.
    const runsOn = key && hostWorthShowing([key, ...otherHostKeys()], 'local')(key) ? hostLabelOf(key, sm?.hostLabel) : undefined;
    // An ssh or docker terminal is on its target, always named: the host its client runs on is only where it left from.
    const target = remoteTargetOf(pty?.command, pty?.args);
    const where = target?.name ?? runsOn;
    const whereTitle = target
      ? `${target.full}, from ${key ? hostLabelOf(key, sm?.hostLabel) : 'this computer'}`
      : key ? hostTitleOf(key, sm?.hostLabel) : undefined;
    const title = titleWorthShowing(execution.renderState?.title, execution.command);
    const known = place.source !== null;
    if (!where && !cwd && !title && !known) return null;
    // An ssh or docker terminal's directory is on its target: where its local client started is never offered in its
    // stead, so until the daemon has a report from the far side the place is not known.
    const shown = target && !['remote', 'unknown', 'pending'].includes(place.source ?? '')
      ? { ...place, cwd: null, project: null, branch: null, source: 'pending' as const }
      : place;
    return { where, whereTitle, cwd, rawCwd, title, place: shown };
  });

  /**
   * A read-only terminal (docs/features/readonly-terminals.md) says so in its header — `read-only`,
   * or `feed ended` once its feeder is done — and a refused key shows one brief hint here.
   */
  const ptyProcessId = $derived.by(() => {
    const pty = execution.outputs.find(o => o.type === 'pty');
    return liveSessionId ?? (pty && pty.type === 'pty' ? pty.attachSessionId : undefined);
  });
  /**
   * What the daemon calls this terminal (docs/design/terminal-names.md): the header leads with it, as every other
   * surface does, and the command line it runs is the tooltip. A name that is only the command leaves the command.
   */
  const daemonName = $derived.by(() => {
    if (!hasPty) return undefined;
    const named = processActivity.nameOf(ptyProcessId);
    return named && named.nameSource !== 'command' && named.name !== execution.command ? named : undefined;
  });
  /**
   * A terminal's header is the one-row tile header (core-state UI, Decision 2) while it runs, and for an ended tile
   * (which keeps its Resume / Dismiss); a finished inline block keeps the compact history header.
   */
  const tileMode = $derived(hasPty && (!execution.endTime || !!endedControls));
  // The daemon's name when it says more than the command line (the rule the history header has always used), else the
  // command as typed: a block is found by what was run.
  const tileName = $derived(daemonName?.name ?? execution.command);
  /** Whether a working orb turns: for as long as its daemon says the terminal is working (processRingFlow's rule). */
  const tileFlow = $derived(
    tileMode && processActivity.get(ptyProcessId)?.state === 'working' ? true : undefined
  );
  /** The pane's tab row this header is lent to, when its pane has tabs (pane-header-slots). */
  const headerSlot = $derived(tileMode && headerHost ? paneHeaderSlots.slotOf(headerHost) : null);
  const tileFacts = $derived.by(() => {
    if (!tileMode) return null;
    const activity = processActivity.get(ptyProcessId);
    const found = execution.outputs.find(o => o.type === 'pty');
    const pty = found?.type === 'pty' ? found : undefined;
    const sm = sessionManagerStore.getSessionManager(pty?.sessionManagerId ?? execution.sessionManagerId ?? '');
    const state = tileState({
      daemon: activity?.state,
      background: activity?.phase === 'background',
      quietSince: activity?.quiet?.since ?? null,
      ended: !!execution.endTime,
      exitCode: execution.exitCode ?? null,
      exitKnown: execution.exitCode !== undefined,
      outcome: execution.outcome,
      // A retired session is no lost connection: a terminal that outlived it is held by the new one, and one that did
      // not is ended by its own report.
      disconnected: !execution.endTime && !!sm && sm.state !== 'connected' && sm.state !== 'retired',
      agent: !!activity?.agent,
      now: activityClock.now
    });
    const place = ptyContext?.place ?? null;
    const key = sm ? managerConnectionKey(sm) : undefined;
    const target = remoteTargetOf(pty?.command, pty?.args);
    const host = hostLabelOf(key, sm?.hostLabel);
    const machine = machineLabel({
      host, hostTitle: key ? hostTitleOf(key, sm?.hostLabel) : null, home: homeHost,
      remote: place?.remoteHost ?? target?.name ?? null
    });
    // The tooltip: the command as run, the program's own title when it says more, and the terminal's name (the
    // default title leads with the project, so the name lives here and in the accessible name).
    const nameTitle = [...new Set([
      execution.command,
      ptyContext?.title && daemonName?.nameSource !== 'title' ? ptyContext.title : null,
      tileName
    ].filter((x): x is string => !!x))].join('\n');
    // The terminal's own identity, from the terminal header's template (Settings → Tile titles).
    // As its pane's CLI tab, or beside a panel peeled out of it, the header names the command first, as the sidebar and the dock do, so the command is
    // called one thing beside its panels (pane-tabs); the template's own pieces follow.
    const template = headerSlot || besidePanels
      ? programFirst(settingsStore.tileTitleTerminal) : settingsStore.tileTitleTerminal;
    const title = formatTileTitle(template, {
      name: tileName, ...agentTitleFacts(activity?.agent, processActivity.nameOf(ptyProcessId)),
      project: place?.project, branch: place?.branch, host: machine, place,
      process: programOf(pty?.command ?? execution.command), state
    });
    const label = tileTitleLabel(title, { name: tileName, state: state.label, cwd: place?.cwd });
    return { state, place, machine, nameTitle, title, label };
  });

  // The tile header's ⋯ menu: everything the header used to show as text buttons, and the place card.
  let tileHeader: { showPlaceCard(): void } | undefined = $state();
  let menuButton: HTMLButtonElement | undefined = $state();
  let menuAt = $state<{ x: number; y: number } | null>(null);
  const menuItems = $derived.by((): ContextMenuItem[] => {
    if (!tileMode) return [];
    const out: ContextMenuItem[] = [];
    if (stopControl && onStop) out.push({ label: stopControlLabel(stopControl), testId: 'menu-stop', disabled: stopControl === 'stopping', action: onStop });
    if (!fillsPane && onToggleFullscreen) out.push({ label: isFullscreen ? 'Standard size' : 'Fullscreen', testId: 'menu-fullscreen', action: onToggleFullscreen });
    if (onToggleStretch && !isFullscreen) out.push({ label: stretched ? 'Inline' : 'Stretch', testId: 'menu-stretch', action: onToggleStretch });
    if (onShowEarlier && !isFullscreen) out.push({ label: 'Earlier output', testId: 'menu-earlier-output', action: onShowEarlier });
    if (!placementControls && onDock && liveSessionId && !execution.endTime) out.push({ label: 'Dock', testId: 'menu-dock', action: onDock });
    const cwd = tileFacts?.place?.cwd;
    out.push({ label: 'Location…', testId: 'menu-location', action: () => tileHeader?.showPlaceCard() });
    if (cwd) out.push({ label: 'Copy path', testId: 'menu-copy-path', action: () => { void copyText(cwd); } });
    return out;
  });
  function toggleMenu() {
    if (menuAt) { closeMenu(); return; }
    const r = menuButton?.getBoundingClientRect();
    if (r) menuAt = { x: r.left, y: r.bottom + 2 };
  }
  function closeMenu() {
    menuButton?.focus({ preventScroll: true });
    menuAt = null;
  }

  const readonlyState = $derived(readonlyTerminals.stateOf(ptyProcessId));
  const readonlyHint = $derived(readonlyTerminals.hinting(ptyProcessId));

  const showNoOutput = $derived(
    !!execution.endTime && execution.outputs.length === 0 && !execution.backgrounded && !execution.dismissed
  );
  /**
   * The room the header asks for beside its buttons before they go to a line of their own: a readable start of the
   * command (all of a short one), its marks and its labels (the start of a long one). Never the last line of the output or the
   * place, which change while a command runs: the header's height must not follow them.
   */
  // A Chinese, Japanese or Korean character is as wide as two others.
  const commandChars = $derived(Math.min(tileName.length + (tileName.match(/[\u2e80-\uffff]/g)?.length ?? 0), 14));
  const labelChars = $derived(
    (showNoOutput ? 10 : 0) + (execution.endTime ? 5 + String(execution.exitCode ?? '').length : 0) + (execution.recovered ? 14 : 0)
    + (execution.dismissed || execution.abandoned || execution.cancelled || execution.backgrounded ? 12 : 0) + (execution.cutOff ? 12 : 0));
  const whatWidth = $derived(
    `calc(${commandChars + 8 + labelChars + (execution.enhanced?.title.length ?? 0)}ch + ${rowMachine ? 84 : 0}px)`);
  // Header-only blocks (an `ls`-less `cd`, a silent command) sit tight against the next prompt.
  const hasContent = $derived(execution.outputs.length > 0 || !!execution.lostSessionId);

  // --- Help and assist: a help card on the command, and X-ray / Grid / Explain on a finished PowerShell block ---
  let blockEl: HTMLElement | undefined = $state();
  let showHelpCard = $state(false);
  let helpTimer: ReturnType<typeof setTimeout> | undefined;
  let explaining = $state(false);
  let xrayHidden = $state(false);
  const assistable = $derived(!hasPty && !!execution.endTime && !!execution.command.trim() && !execution.command.trim().startsWith('/'));
  const hasObjects = $derived(execution.outputs.some(o => o.type === 'object'));

  let hoveringCommand = $state(false);
  // The card is part of the header and opens under its buttons, so it stays while the pointer is anywhere on the header.
  function leaveHeader() {
    clearTimeout(helpTimer);
    helpTimer = setTimeout(() => { showHelpCard = false; }, 400);
  }
  // The card is for a pointer resting on the command, including one that arrived while the block was still running:
  // the browser does not send another mouseenter when the block finishes, so the hover is remembered, not re-asked.
  $effect(() => {
    if (!hoveringCommand || showHelpCard || !assistable || !assistOn(assistHoverHelp)) return;
    const show = setTimeout(() => { showHelpCard = true; }, 600);
    return () => clearTimeout(show);
  });

  // Grid asks every object result in the block to show its grid (a result may be on Styled or Text), then focuses
  // the first grid's filter once it is drawn.
  let gridRequest = $state(0);

  async function focusGrid() {
    collapsed = false;
    gridRequest += 1;
    await tick();
    const filter = blockEl?.querySelector<HTMLInputElement>('.grid-filter');
    filter?.scrollIntoView({ block: 'nearest' });
    filter?.focus();
  }

  $effect(() => () => clearTimeout(helpTimer));
</script>

<!-- data-execution-id: a `pending-…` id means the daemon has not started the command yet. -->
<div
  bind:this={blockEl}
  class="execution-block"
  class:fullscreen={filled}
  class:fills-pane={fillsPane}
  class:stretched={stretched && !isFullscreen}
  class:running-terminal={hasPty && !execution.endTime}
  class:xterm-card={inShell && hasPty}
  class:recovered={!!execution.recovered}
  class:needs-you={needsYou}
  data-execution-id={execution.id}
  data-command={execution.command}
  data-session-manager-id={execution.sessionManagerId || undefined}
>
  <!--
    The header is the block's keyboard handle: Terminal.svelte moves focus between headers
    (Alt+Up from the input, then arrows) and acts on the controls inside the focused one.
    data-live marks a block still doing something, so `n` / `p` can jump between those.
  -->
  {#snippet lifecycleBadge()}
    {#if execution.dismissed === 'not-found'}
      <!-- The cancel was answered not-found: nothing on the server will ever complete it. -->
      <span
        class="badge dismissed"
        data-testid="execution-dismissed"
        data-reason="not-found"
        title="The session server no longer has this command (it restarted, or the session is gone)."
      >Ended — the server no longer has this command</span>
    {:else if execution.dismissed}
      <!-- Ended here by the user's Dismiss: the server never confirmed it stopped. -->
      <span
        class="badge dismissed"
        data-testid="execution-dismissed"
        data-reason="user"
        title="Dismissed here after the server did not confirm the stop. Anything it still sends is ignored."
      >Stopped — the server did not confirm</span>
    {:else if execution.abandoned}
      <!-- The daemon gave up waiting for it to honour the cancel; it is still running there. -->
      <span
        class="badge abandoned"
        data-testid="execution-abandoned"
        title="It ignored the cancel and is still running on the host. Later commands in this tab queue behind it until it ends or the session is stopped."
      >Abandoned — did not stop when cancelled; later commands queue behind it until it ends or the session is stopped</span>
    {:else if execution.cutOff}
      <span class="badge cut-off" data-testid="execution-cut-off"
        title="The session server restarted while this ran. Rerun starts it again.">cut off, not run again</span>
    {:else if execution.cancelled}
      <span class="badge cancelled">(cancelled)</span>
    {:else if execution.backgrounded}
      <span class="badge backgrounded">(backgrounded)</span>
    {/if}
  {/snippet}
  {#snippet stateBadges()}
    {#if execution.recovered}
      <!--
        Read back from a transcript the previous session daemon persisted. Additive to the
        outcome badge: a recovered command still has its exit code, it just ran on a runspace
        that no longer exists.
      -->
      <span
        class="badge recovered"
        data-testid="recovered-execution"
        title="Ran before the background service restarted; this is the saved record."
      >before restart</span>
    {/if}
    {#if readonlyState}
      <span
        class="badge readonly"
        data-testid="readonly-badge"
        data-state={readonlyState}
        title={readonlyState === 'ended'
          ? 'Read-only terminal whose feed has ended: its last screen is kept. Close it when you are done.'
          : 'Read-only terminal: a program streams into it, and nothing you type is sent'}
      >{readonlyState === 'ended' ? FEED_ENDED_LABEL : READONLY_LABEL}</span>
    {/if}
    {#if readonlyHint}
      <span class="readonly-hint" role="status" data-testid="readonly-hint">{READONLY_KEY_HINT}</span>
    {/if}
  {/snippet}
  {#snippet tileBadges()}
    {#if execution.dismissed || execution.abandoned || execution.cancelled || execution.backgrounded}{@render lifecycleBadge()}{/if}
    {@render stateBadges()}
    <TypingNote processId={execution.endTime ? null : liveSessionId} />
  {/snippet}
  {#snippet tileStatus()}
    {#if isFullscreen && hiddenAttention > 0}
      <button type="button" class="ctrl-btn attention-btn" data-testid="hidden-attention" onclick={onToggleFullscreen}
        title="Leave full screen to see them">
        {hiddenAttention === 1 ? '1 terminal needs you' : `${hiddenAttention} terminals need you`}
      </button>
    {/if}
    {#if check}
      <button type="button" class="ctrl-btn check-chip" data-testid="execution-checks-chip" data-state={check.state}
        data-tone={outcomeTone(check.outcome)}
        onclick={() => openChecksPanel(check)}
        title="Open the Checks panel for {check.repoRoot ?? check.cwd ?? 'this repository'}">
        <span class="check-dot" aria-hidden="true"></span>Checks{check.state === 'running' ? '' : ` · ${countsLabel(check)}`}
      </button>
    {/if}
  {/snippet}
  {#snippet tileHover()}
    {#if stopControl}
      <!-- Mouse / pen: on hover. Touch: only the focused tile draws it (touch-focused-only); the rest reach it by ⋯. -->
      <button type="button" class="header-icon stop-icon" class:touch-focused-only={!focused}
        class:dismiss={stopControl === 'dismiss'}
        data-testid="execution-stop" data-state={stopControl} disabled={stopControl === 'stopping'} onclick={onStop}
        title={stopControl === 'stop' ? 'Stop: end this terminal\'s process' : stopControl === 'stopping'
          ? 'Waiting for the server to stop it' : 'The server did not confirm the stop — dismiss this block here'}
      >{#if stopControl === 'stop'}<span aria-hidden="true">■</span><span class="visually-hidden-text">{stopControlLabel(stopControl)}</span>{:else}{stopControlLabel(stopControl)}{/if}</button>
    {/if}
    {#if onShowEarlier && !isFullscreen && !fillsPane}
      <button type="button" class="header-icon" data-testid="earlier-output" onclick={onShowEarlier}
        title="Earlier output: scroll up to the output above this terminal"><span aria-hidden="true">↑</span><span class="visually-hidden-text">Earlier output</span></button>
    {/if}
    {#if !fillsPane}
      <button type="button" class="header-icon" data-action="fullscreen" onclick={onToggleFullscreen}
        title={isFullscreen ? 'Standard size (double-click the header)' : 'Fullscreen (double-click the header)'}
      ><span aria-hidden="true">{isFullscreen ? '⤡' : '⤢'}</span><span class="visually-hidden-text">{isFullscreen ? 'Standard' : 'Fullscreen'}</span></button>
    {/if}
  {/snippet}
  {#snippet tileTrailing()}
    {#if placementControls && !execution.endTime}
      {@render placementControls(menuItems)}
    {:else if menuItems.length > 0}
      <button type="button" class="header-icon" data-testid="header-more" bind:this={menuButton}
        aria-haspopup="menu" aria-expanded={menuAt !== null} title="More" aria-label="More actions" onclick={toggleMenu}>⋯</button>
    {/if}
    {#if closeControl && !execution.endTime}
      {@render closeControl()}
    {:else if endedControls && execution.endTime}
      {@render endedControls()}
    {/if}
    {@render clearControl('header-icon')}
  {/snippet}
  {#snippet clearControl(look: 'header-icon' | 'ctrl-btn')}
    {#if onClear && execution.endTime}
      <button type="button" class={look} data-testid="execution-clear" onclick={onClear}
        title="Clear this output for good; the command stays in your history" aria-label="Clear this output">✕</button>
    {/if}
  {/snippet}
  {#snippet earlierFade()}
    {#if tileMode && onShowEarlier && !isFullscreen && !firstRowShown}
      <!-- Decision 2: a 20 px fade at the terminal's top edge says there is earlier output above it; pressing its words
           goes there (the same act as `⋯ → Earlier output`). Only the words take the pointer: the terminal's own top
           rows stay the terminal's. It hangs from the header, which stays in sight while the terminal's top scrolls
           under it; a header lent to a pane's tabs leaves it at the top of the terminal. -->
      <div class="earlier-fade" class:under-header={!headerSlot} data-testid="earlier-fade">
        <button type="button" class="earlier-fade-label" onclick={onShowEarlier}
          title="Earlier output: scroll up to the output above this terminal">earlier output</button>
      </div>
    {/if}
  {/snippet}
  <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
  <div
    class="command-header"
    class:pane-reveal-host={!!placementControls || tileMode}
    class:draggable={!!onHeaderDrag}
    class:has-content={hasContent}
    class:tile-row={tileMode}
    class:beside={besidePanels}
    class:focused={tileMode && focused}
    class:needs={tileMode && tileFacts?.state.tone === 'needs'}
    data-testid={tileMode ? headerTestId : undefined}
    data-process-id={tileMode && headerTestId ? ownerProcessId : undefined}
    data-state={tileFacts?.state.orb}
    onpointerdown={onHeaderDrag ? (e) => onHeaderDrag(e, e.currentTarget as HTMLElement) : undefined}
    onmouseenter={() => clearTimeout(helpTimer)}
    onmouseleave={leaveHeader}
    ondblclick={tileMode && !fillsPane && onToggleFullscreen ? (e) => {
      if (!(e.target as HTMLElement).closest('button, a, input, [role="button"], [role="dialog"]')) onToggleFullscreen();
    } : undefined}
    tabindex="0"
    role="group"
    aria-label={tileFacts ? tileFacts.label : `Command: ${execution.command}`}
    data-block-header
    data-live={!execution.endTime ? '' : undefined}
    use:moveInto={headerSlot}
  >
    {#if tileMode && tileFacts}
      <TileHeader bind:this={tileHeader}
        title={tileFacts.title}
        nameTitle={tileFacts.nameTitle}
        headerState={tileFacts.state}
        place={tileFacts.place}
        machine={tileFacts.machine}
        {desktopId}
        {ownerProcessId}
        badges={tileBadges}
        mail={mail}
        status={tileStatus}
        hover={tileHover}
        trailing={tileTrailing}
        showWhere
        flow={tileFlow} />
      {#if !headerSlot && !collapsed}{@render earlierFade()}{/if}
    {:else}
    <div class="what" style:flex-basis={whatWidth}>
    <button
      type="button"
      class="collapse-toggle"
      onclick={() => { collapsed = !collapsed; userToggled = true; onUserToggle?.(!collapsed); }}
      title={collapsed ? 'Expand' : 'Collapse'}
      aria-label={collapsed ? 'Expand the output' : 'Collapse the output'}
      aria-expanded={!collapsed}
    >
      {collapsed ? '\u25B8' : '\u25BE'}
    </button>
    <span class="prompt">$</span>
    <!-- A long preview of the output beside it takes no more than what is left of the line. -->
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <span class="command" class:has-card={showHelpCard} style:min-width="min({commandChars}ch, 100%)" onmouseenter={() => { hoveringCommand = true; }} onmouseleave={() => { hoveringCommand = false; }}>
      {#if daemonName}<span class="command-text" data-testid="pty-name" title={execution.command}>{daemonName.name}</span>{:else}<span class="command-text" title={execution.command}>{execution.command}</span>{/if}
      {#if showHelpCard}
        <HelpCard line={execution.command} sessionManagerId={execution.sessionManagerId} onClose={() => { showHelpCard = false; hoveringCommand = false; }} />
      {/if}
    </span>
    {#if collapsed && lastLine && !failureTail.length}
      <span class="last-line" title={lastLine}>{lastLine}</span>
    {/if}
    {#if rowMachine}
      <span class="machine-col" data-testid="row-machine" title={rowMachine}>{rowMachine}</span>
    {/if}
    {#if execution.dismissed || execution.abandoned || execution.cancelled || execution.backgrounded}
      {@render lifecycleBadge()}
    {:else if execution.endTime && execution.exitCode !== undefined}
      {#if execution.exitCode === 0}
        <span class="badge success">✓</span>
      {:else if outcomeTone(execution.outcome) === 'alarm'}
        <!-- The machinery failed (the daemon's outcome): a missing program, a kill, a lost link. -->
        <span class="badge exit-code" data-testid="execution-exit" data-tone="alarm"
          title={causeWords(execution.outcome) ?? `exit ${execution.exitCode}`}>✗ {execution.exitCode}</span>
      {:else}
        <!-- It ran and gave its result (failing tests, a finding): a verdict to read, not an error of the terminal. -->
        <span class="badge exit-finding" data-testid="execution-exit" data-tone={outcomeTone(execution.outcome)}
          title={causeWords(execution.outcome) ?? `exit ${execution.exitCode}`}>exit {execution.exitCode}</span>
      {/if}
    {:else if execution.endTime}
      <!-- Ended with no status to report (one the daemon could not learn — a terminal adopted in a
           live upgrade — or a block ended for it): no verdict, never a ✗. -->
      <span class="badge exit-unknown" data-testid="exit-unknown" title={causeWords(execution.outcome) ?? 'Ended — its exit status is not known'}>ended</span>
    {/if}
    {@render stateBadges()}
    {#if hasPty}<TypingNote processId={execution.endTime ? null : liveSessionId} />{/if}
    {#if ptyContext}
      <span class="pty-context" data-testid="pty-context">
        {#if ptyContext.where}
          <span class="pty-host" data-testid="pty-host" title={`Running on ${ptyContext.whereTitle}`}>{ptyContext.where}</span>
        {/if}
        {#if ptyContext.place.source !== null}
          <PlaceCwd place={ptyContext.place} hostLine={ptyContext.whereTitle ?? null} />
        {/if}
        {#if ptyContext.title && daemonName?.nameSource !== 'title'}
          <span class="pty-title" data-testid="pty-title" title={ptyContext.title}>{ptyContext.title}</span>
        {/if}
      </span>
    {/if}
    {#if showNoOutput}
      <!-- Inline in the header: an empty command costs one line, not two. -->
      <span class="no-output">no output</span>
    {/if}
    {#if execution.enhanced}
      <span class="enhanced-as" data-testid="execution-enhanced"
        title={execution.enhanced.view === false ? `Ran ${execution.enhanced.title} instead of the standard command` : `Opened as ${execution.enhanced.title} instead of the standard command's text`}>{execution.enhanced.title}</span>
    {/if}
    </div>
    <div class="controls">
      {#if stopControl}
        <button
          type="button"
          class="ctrl-btn stop-btn"
          class:dismiss={stopControl === 'dismiss'}
          data-testid="execution-stop"
          data-state={stopControl}
          disabled={stopControl === 'stopping'}
          onclick={onStop}
          title={stopControl === 'stop'
            ? (hasPty ? 'Stop: end this terminal\'s process' : 'Stop this command')
            : stopControl === 'stopping'
              ? 'Waiting for the server to stop it'
              : 'The server did not confirm the stop — dismiss this block here'}
        >
          {stopControlLabel(stopControl)}
        </button>
      {/if}
      {#if check}
        <button type="button" class="ctrl-btn check-chip" data-testid="execution-checks-chip" data-state={check.state}
          data-tone={outcomeTone(check.outcome)}
          onclick={() => openChecksPanel(check)}
          title="Open the Checks panel for {check.repoRoot ?? check.cwd ?? 'this repository'}">
          <span class="check-dot" aria-hidden="true"></span>Checks{check.state === 'running' ? '' : ` · ${countsLabel(check)}`}
        </button>
      {/if}
      {#if assistable && assistOn(assistResultActions)}
        {#if execution.xray && execution.xray.stages.length > 1}
          <button type="button" class="ctrl-btn" data-testid="execution-xray" aria-pressed={!xrayHidden}
            onclick={() => { xrayHidden = !xrayHidden; collapsed = false; }}
            title={xrayHidden ? 'Show what each pipeline stage passed on' : 'Hide the pipeline X-ray'}>X-ray</button>
        {/if}
        {#if hasObjects}
          <button type="button" class="ctrl-btn" data-testid="execution-grid" onclick={focusGrid}
            title="Filter, sort and select this result (rows you tick become $sel)">Grid</button>
        {/if}
        <button type="button" class="ctrl-btn" data-testid="execution-explain" aria-pressed={explaining}
          onclick={() => { explaining = !explaining; collapsed = false; }}
          title="What each part of this line did, and which parameter each argument bound to">Explain</button>
      {/if}
      {#if onRerun && (execution.endTime || execution.cutOff) && execution.command.trim()}
        <button type="button" class="ctrl-btn" data-testid="execution-rerun" onclick={onRerun}
          title={`Run again: ${execution.command}`}>Rerun</button>
      {/if}
      {#if onRunStandard}
        <button type="button" class="ctrl-btn" data-testid="execution-run-standard" onclick={onRunStandard}
          title={`Run the standard command: ${execution.command}`}>Run standard</button>
      {/if}
      {#if !hasPty && execution.endTime && execution.command.trim()}
        <button type="button" class="ctrl-btn" data-testid="execution-form"
          onclick={() => commandForm.open({ line: execution.command, sessionManagerId: execution.sessionManagerId })}
          title="Open this command as a form, filled in as it ran">Form</button>
      {/if}
      {#if hasPty && placementControls && !execution.endTime}
        {@render placementControls([])}
      {:else if hasPty && onDock && liveSessionId && !execution.endTime}
        <button type="button" class="ctrl-btn" data-testid="execution-dock" onclick={onDock}
          title="Dock this terminal to the right rail — it keeps running">
          Dock
        </button>
      {/if}
      {#if hasPty && !fillsPane}
        {#if isFullscreen && hiddenAttention > 0}
          <button type="button" class="ctrl-btn attention-btn" data-testid="hidden-attention" onclick={onToggleFullscreen}
            title="Leave full screen to see them">
            {hiddenAttention === 1 ? '1 terminal needs you' : `${hiddenAttention} terminals need you`}
          </button>
        {/if}
        {#if onShowEarlier && !isFullscreen}
          <button type="button" class="ctrl-btn earlier-btn" data-testid="earlier-output" onclick={onShowEarlier}
            title="Scroll up to the output above this terminal">
            <span aria-hidden="true">↑</span> Earlier output
          </button>
        {/if}
        {#if onToggleStretch && !isFullscreen}
          <button type="button" class="ctrl-btn" data-action="stretch" data-stretched={stretched ? '' : undefined}
            onclick={onToggleStretch}
            title={stretched ? 'Show this agent at the standard block size, with more of the transcript around it' : 'Stretch this agent to fill the pane'}>
            {stretched ? 'Inline' : 'Stretch'}
          </button>
        {/if}
        {#if isFullscreen}
          <button type="button" class="ctrl-btn" data-action="fullscreen" onclick={onToggleFullscreen} title="Standard size">
            Standard
          </button>
        {:else}
          <button type="button" class="ctrl-btn" data-action="fullscreen" onclick={onToggleFullscreen} title="Fullscreen">
            Fullscreen
          </button>
        {/if}
      {/if}
      {#if hasPty && closeControl && !execution.endTime}
        {@render closeControl()}
      {:else if hasPty && endedControls && execution.endTime}
        {@render endedControls()}
      {/if}
      {@render clearControl('ctrl-btn')}
    </div>
    {/if}
  </div>

  {#if menuAt}
    <div use:portal data-testid="header-menu">
      <ContextMenu items={menuItems} x={menuAt.x} y={menuAt.y} label="Terminal" onClose={closeMenu} />
    </div>
  {/if}

  <!--
    Collapse hides the content via CSS rather than unmounting it. An unmount no longer kills the
    process (InlinePtyTerminal re-attaches on remount), but keeping the xterm mounted while
    collapsed is still cheaper than a re-attach round trip and a screen repaint on expand.
    Non-PTY outputs are cheap to keep mounted while hidden.
  -->
  {#if capped}
    <button type="button" class="show-all" data-testid="show-all-lines" onclick={() => (capLifted = true)}>Show all lines</button>
  {/if}
  {#if collapsed && failureTail.length > 0}
    <pre class="failure-tail" data-testid="failure-tail">{failureTail.join('\n')}</pre>
  {/if}
  <!-- A row the list's rule collapsed stays mounted (hidden): its output is still the block's text, for find, copy and
       anything that reads the transcript; only a row the user collapsed is unmounted, as before. -->
  {#if hasPty || !collapsed || (autoCollapsed && !userToggled)}
    <div class="content" class:collapsed={collapsed} class:pty-fullscreen-content={hasPty && filled}
      class:capped style:--cap-lines={capped ? capLines : undefined}>
      {#if headerSlot}{@render earlierFade()}{/if}
      {#if explaining}
        <ExplainPanel line={execution.command} sessionManagerId={execution.sessionManagerId} />
      {/if}
      {#if execution.xray && execution.xray.stages.length > 1 && !xrayHidden}
        <PipelineXray report={execution.xray} sessionManagerId={execution.sessionManagerId} viewKey={execution.id} />
      {/if}
      {#each groupOutputs(execution.outputs) as group (group.key)}
        {#if group.type === 'text'}
          <OutputBlock block={group.block.block} />
        {:else if group.type === 'objects'}
          <ObjectResult objects={group.objects} sessionManagerId={execution.sessionManagerId} viewKey={`${execution.id}:${group.key}`} {gridRequest} />
        {:else if group.type === 'error'}
          <div class="error-message">{group.message}</div>
          {#if group.connectFailed}<ConnectFailedActs failed={group.connectFailed} />{/if}
        {:else if group.type === 'info'}
          <div class="info-message">{group.message}{#if group.startAgain}<SlotStartAgain executionId={execution.id} remoteCompile={group.startAgain.remoteCompile} />{/if}{#if group.runAgain && liveSessionId && !execution.endTime}<RunAgain executionId={execution.id} line={group.runAgain} />{/if}</div>
        {:else if group.type === 'ai-response'}
          <div class="ai-response">
            <pre class="ai-response-content">{group.output.content}{#if !group.output.done}<span class="ai-cursor">|</span>{/if}</pre>
            {#if group.output.done}
              <button
                type="button"
                class="copy-btn"
                onclick={() => {
                  navigator.clipboard.writeText(group.output.content);
                  copyLabel = 'Copied!';
                  setTimeout(() => { copyLabel = 'Copy'; }, 1500);
                }}
              >{copyLabel}</button>
            {/if}
          </div>
        {:else if group.type === 'prompt'}
          <ConsolePrompt promptId={group.promptId} />
        {:else if group.type === 'pty'}
          {@const brief = briefInArgs(group.args)}
          {#if brief}<ProjectBriefLine {brief} />{/if}
          <InlinePtyTerminal
            command={group.command}
            args={group.args}
            psSessionId={group.psSessionId}
            attachSessionId={group.attachSessionId ?? liveSessionId}
            sessionManagerId={group.sessionManagerId}
            cwd={group.cwd}
            cwdOf={group.cwdOf}
            respawnOf={group.respawnOf}
            continueOf={group.continueOf}
            fromCommand={group.fromCommand}
            submittedAt={(execution.submittedAt ?? execution.startTime).getTime()}
            untyped={execution.untyped}
            executionId={execution.id}
            {ownerProcessId}
            isFullscreen={filled}
            {refreshToken}
            completed={!!execution.endTime}
            onSessionCreated={(sid, launch) => onPtySessionCreated?.(execution.id, sid, launch)}
            onSessionExited={(sid, code) => onPtySessionExited?.(execution.id, code, sid)}
            onFocus={onPtyFocus}
            onBlur={onPtyBlur}
            cardSize={filled ? null : cardSize}
            onUserSized={onCardUserSized}
          />
        {/if}
      {/each}
      <!--
        A tombstone for a session the daemon restart took. The error text says what was lost; this
        is the only thing that can retire the record behind it, without which the same tombstone
        is drawn again on every reload for the life of the desktop.
      -->
      {#if execution.lostSessionId}
        <PaneInterruptionMarker
          sessionId={execution.lostSessionId}
          sessionManagerId={execution.sessionManagerId}
        />
      {/if}
    </div>
  {/if}
</div>

<style>
  .visually-hidden-text {
    position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden;
    clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0;
  }
  .stop-icon { color: var(--fg-secondary); }
  .stop-icon.dismiss { color: var(--state-fail); font-size: 11px; }
  /* A tile's header is one 28 px row (`.tile-row`, global.css): no rounded corners or gap of a history block's. */
  .command-header.tile-row { border-radius: 0; gap: 8px; margin-bottom: 0; }
  .running-terminal > .command-header.tile-row { background: var(--bg-secondary); }
  .running-terminal > .command-header.tile-row.focused { background: var(--bg-elevated); }
  /* Its longer, program-first title gives up pieces instead of pushing ⋯ and × onto a second row. */
  .command-header.tile-row.beside :global(.th-left) { flex: 1 1 0; }
  /* What is only in sight on hover must not hold room there: the name is what gets cut. Its acts are in the ⋯. */
  .command-header.tile-row.beside :global(.hover-row),
  .command-header.tile-row.beside :global(.pane-controls button:not(.more)) { display: none; }
  .check-chip { display: inline-flex; align-items: center; gap: 5px; }
  .check-dot { width: 7px; height: 7px; border-radius: 50%; background: var(--text-muted); }
  .check-chip[data-state='running'] .check-dot { background: var(--accent); }
  /* Red only for the machinery's fault (the daemon's outcome); failing tests are a finding. */
  .check-chip[data-state='failed'] .check-dot { background: var(--intent-info); }
  .check-chip[data-tone='alarm'] .check-dot { background: var(--intent-error); }
  .check-chip[data-state='passed'] .check-dot { background: var(--intent-success); }
  .execution-block {
    margin-bottom: var(--spacing-xs);
    position: relative;
  }

  .execution-block:has(.command-header.has-content) {
    margin-bottom: var(--spacing-sm);
  }

  /* `:has(...)` too: the spacing rule above outranks a plain `.fullscreen`, and a bottom margin on a box placed
     with inset 0 is a strip of the page left under the terminal (8px under every full-size terminal with a header). */
  .execution-block.fullscreen,
  .execution-block.fullscreen:has(.command-header.has-content) {
    position: absolute;
    inset: 0;
    z-index: 5;
    background: var(--bg-primary);
    margin: 0;
    display: flex;
    flex-direction: column;
  }

  /* One view tall and edge to edge, but in the flow: the transcript scrolls past it, above and below.
     The scroller's side padding is undone here rather than removed there, so the blocks around keep it.
     --shelf-took: terminal/follow-end.svelte.ts, shelfChanged. */
  .execution-block.fullscreen.stretched,
  .execution-block.fullscreen.stretched:has(.command-header.has-content) {
    position: relative;
    inset: auto;
    z-index: auto;
    box-sizing: border-box;
    height: calc(100% + var(--shelf-took, 0px));
    margin: 0 calc(-1 * var(--view-pad, 0px));
  }

  /* A running terminal can be taller than its pane: its name, state and controls stay in sight while any
     of it is. Above the terminal's own layers (InlinePtyTerminal's go up to 6). */
  .running-terminal > .command-header {
    position: sticky;
    top: 0;
    z-index: 7;
    background: var(--bg-primary);
  }

  .running-terminal.fullscreen > .command-header {
    background: var(--bg-tertiary);
  }

  /* A terminal in a shell's transcript is a container nested in the shell's frame (inShell): an inset card one
     border in, its own header bar on top, the terminal's background below. Neutral greys only (focus is not state);
     the needs-you bar stays the header's own. */
  .execution-block.xterm-card {
    border: 1px solid var(--border-strong, var(--border-color));
    border-radius: 6px;
    background: var(--term-bg, var(--bg-primary));
    overflow: clip;
    margin: var(--spacing-xs) 0 var(--spacing-sm);
  }
  .execution-block.xterm-card > .command-header { background: var(--bg-secondary); }
  .execution-block.xterm-card > .command-header:not(.tile-row) { padding: 2px var(--spacing-sm); border-bottom: 1px solid var(--border-color); border-radius: 0; }
  .execution-block.xterm-card > .command-header.tile-row.focused { background: var(--bg-elevated); }
  .execution-block.xterm-card:focus-within { border-color: var(--border-focus); }
  /* Full size it is still a card in the shell's frame: inset, the frame's edge in sight around it. */
  .execution-block.xterm-card.fullscreen:not(.stretched),
  .execution-block.xterm-card.fullscreen:not(.stretched):has(.command-header.has-content) {
    inset: var(--spacing-xs);
    margin: 0;
    /* The strip between the card and the frame is the frame's, not the transcript showing through. */
    box-shadow: 0 0 0 var(--spacing-xs) var(--bg-primary);
  }
  .execution-block.xterm-card.fullscreen.stretched,
  .execution-block.xterm-card.fullscreen.stretched:has(.command-header.has-content) {
    margin: 0;
  }

  .earlier-btn {
    white-space: nowrap;
  }

  .running-terminal > .content { position: relative; }
  .earlier-fade {
    position: absolute;
    top: 0;
    left: 0;
    right: 0;
    height: 20px;
    z-index: 7;
    display: flex;
    justify-content: center;
    align-items: flex-start;
    pointer-events: none;
    background: linear-gradient(to bottom, color-mix(in srgb, var(--term-bg, var(--bg-primary)) 92%, transparent), transparent);
  }
  /* Past the header's own bottom line. */
  .earlier-fade.under-header { top: calc(100% + 1px); }
  .earlier-fade-label {
    pointer-events: auto;
    padding: 0 6px;
    border: 0;
    border-radius: 0 0 4px 4px;
    /* The terminal's first line runs on under it. */
    background: var(--term-bg, var(--bg-primary));
    color: var(--fg-muted);
    font: inherit;
    font-size: 10.5px;
    line-height: 14px;
    cursor: pointer;
  }
  .earlier-fade-label:hover,
  .earlier-fade-label:focus-visible {
    color: var(--fg-secondary);
    background-image: linear-gradient(var(--surface-hover-scrim), var(--surface-hover-scrim));
    outline: none;
  }

  .content.capped {
    height: calc(var(--cap-lines) * 1.35em + 8px);
    overflow: hidden;
    display: flex;
    flex-direction: column;
    justify-content: flex-end;
  }

  .show-all {
    margin-left: 24px;
    background: transparent;
    border: 0;
    color: var(--fg-muted, #9aa0a6);
    font-size: 11px;
    cursor: pointer;
  }

  .execution-block.needs-you {
    border-left: 3px solid var(--state-needs, #e5a50a);
    outline: 1px solid var(--state-needs, #e5a50a);
  }

  .last-line {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 12px;
    color: var(--fg-faint, #6f7378);
  }

  .machine-col {
    flex: 0 0 76px;
    width: 76px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    text-align: right;
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
  }

  .failure-tail {
    margin: 0 0 0 24px;
    padding: 2px 8px;
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    border-left: 1px solid var(--state-fail, #e06c75);
    white-space: pre-wrap;
    overflow-wrap: anywhere; /* a long path breaks at the pane, it is never cut */
  }

  .content.collapsed {
    display: none;
  }

  /* A tile's header is its handle (onHeaderDrag): grabbed anywhere but its controls. */
  .command-header.draggable {
    cursor: grab;
    -webkit-user-select: none;
    user-select: none;
    touch-action: none;
  }

  .command-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    border-radius: 3px;
    outline: none;
  }

  /* Anchors the help card: under the whole header, never over its buttons. `:where`, so a running terminal's header
     stays sticky (above), which anchors it as well. */
  .command-header:where(:not(.tile-row)) { position: relative; }

  /* In a narrow pane the buttons go to a line of their own instead of squeezing the command to nothing: when `.what`
     has less room beside them than it asks for (whatWidth). */
  .command-header:not(.tile-row) {
    flex-wrap: wrap;
    row-gap: 2px;
  }

  /* Everything that says what ran and how it went. One line, always. */
  .what {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    flex: 1 1 auto;
    min-width: 0;
  }

  .command-header.has-content {
    margin-bottom: 2px;
  }

  /* The keyboard cursor through history: visible, but not a heavy box. */
  .command-header:focus-visible {
    background: color-mix(in srgb, var(--accent-blue) 14%, transparent);
    box-shadow: -2px 0 0 var(--accent-blue);
  }

  .fullscreen .command-header {
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
    margin-bottom: 0;
  }
  .fullscreen .command-header.tile-row { padding: 0 6px 0 5px; background: var(--bg-secondary); }
  .fullscreen .command-header.tile-row.focused { background: var(--bg-elevated); border-bottom-color: var(--border-focus); }

  /* The header's chrome is not the command: a selection shows, and copies, "$ command" and nothing else. */
  .collapse-toggle, .badge, .pty-context, .no-output, .enhanced-as, .controls {
    user-select: none;
  }

  .collapse-toggle {
    background: none;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 0 2px;
    font-size: 0.85em;
    line-height: 1;
  }

  .collapse-toggle:hover {
    color: var(--fg-primary);
  }

  .prompt {
    color: var(--accent-green);
    font-weight: bold;
  }

  /* The command, the last line and the place give way first (down to the command's own minimum), so a label is cut only
     when nothing else is left to cut. */
  .what > .command, .what > .last-line, .what > .pty-context {
    flex-shrink: 1000;
  }

  .command {
    color: var(--fg-primary);
    min-width: 0;
    display: flex;
  }

  /* One line, however long the command: a long script path wrapped the header onto three lines and pushed the
     terminal down. The whole line is its tooltip. */
  .command-text {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .badge {
    font-size: 0.9em;
  }

  /* A long label ("Ended — the server no longer has this command") is cut before it lies over the buttons. */
  .what > .badge, .what > .no-output, .what > .readonly-hint {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* How it ended is a few characters, and always whole. */
  .what > .badge:is(.success, .exit-code, .exit-finding, .exit-unknown) {
    flex-shrink: 0;
  }

  /* Where the terminal is: shrinks (and ellipsizes) before the command or the controls do. */
  .pty-context {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
    flex: 1 1 auto;
    overflow: hidden;
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .pty-context > span {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }

  .pty-host {
    flex-shrink: 0;
    padding: 0 4px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
  }

  .pty-title {
    font-style: italic;
  }

  .pty-title::before {
    content: '\2014  ';
  }

  .badge.cancelled {
    color: var(--accent-yellow);
  }

  .badge.backgrounded {
    color: var(--accent-blue);
  }

  .badge.success {
    color: var(--accent-green);
  }

  .badge.exit-code {
    color: var(--stderr);
  }

  /* Muted: the server went, the command did not fail. */
  .badge.cut-off,
  .badge.exit-unknown {
    color: var(--fg-muted);
  }

  .badge.exit-finding {
    color: var(--fg-muted);
  }

  .badge.exit-finding[data-tone='finding'] {
    color: var(--intent-info);
  }

  .badge.dismissed {
    color: var(--accent-yellow);
    font-style: italic;
  }

  .badge.abandoned {
    color: var(--stderr);
    font-style: italic;
  }

  /* Muted, never a warning colour: nothing broke — this is history read back from the saved record. */
  .badge.recovered {
    color: var(--fg-muted);
    background: var(--bg-tertiary, transparent);
    font-size: 0.75em;
    padding: 0 0.4em;
    border: 1px solid var(--border-color, var(--fg-muted));
    border-radius: 3px;
    letter-spacing: 0.02em;
    white-space: nowrap;
  }

  .badge.readonly {
    color: var(--fg-muted);
    font-size: 0.75em;
    padding: 0 0.4em;
    border: 1px solid var(--fg-muted);
    border-radius: 3px;
    letter-spacing: 0.02em;
  }

  .badge.readonly[data-state='ended'] {
    border-style: dashed;
  }

  .readonly-hint {
    font-size: 0.75em;
    color: var(--intent-warning, #b58900);
  }

  .execution-block.recovered {
    border-left: 2px dashed var(--fg-muted);
    padding-left: var(--spacing-xs, 4px);
  }

  .controls {
    margin-left: auto;
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    min-width: 0;
    gap: var(--spacing-xs);
  }

  .ctrl-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .ctrl-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }

  .ctrl-btn:disabled {
    cursor: default;
    opacity: 0.6;
  }

  .attention-btn {
    color: var(--accent-yellow);
    border-color: var(--intent-warning, var(--accent-yellow));
  }

  .stop-btn:hover:not(:disabled) {
    border-color: var(--stderr);
  }

  .stop-btn.dismiss {
    color: var(--accent-yellow);
    border-color: var(--accent-yellow);
  }

  .content {
    padding-left: var(--spacing-md);
  }

  .fullscreen .content {
    padding-left: 0;
  }

  .pty-fullscreen-content {
    flex: 1;
    display: flex;
    flex-direction: column;
    min-height: 0;
  }

  .error-message {
    color: var(--stderr);
    white-space: pre-wrap;
    word-break: break-word;
  }

  .info-message {
    color: var(--info);
    /* Several lines are several lines (/help prints a list), as in an error. */
    white-space: pre-wrap;
    word-break: break-word;
    font-size: 0.9em;
    font-style: italic;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-blue) 10%, var(--bg-primary));
    border-left: 2px solid var(--accent-blue);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .enhanced-as {
    color: var(--fg-muted);
    font-size: 0.8em;
    white-space: nowrap;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .no-output {
    color: var(--fg-muted);
    font-style: italic;
    font-size: 0.8em;
  }

  .ai-response {
    position: relative;
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-cyan) 8%, var(--bg-primary));
    border-left: 2px solid var(--accent-cyan);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .ai-response-content {
    margin: 0;
    white-space: pre-wrap;
    word-break: break-word;
    font-family: var(--font-mono);
    font-size: var(--font-size);
    color: var(--fg-primary);
    line-height: 1.5;
  }

  .ai-cursor {
    animation: blink 1s step-end infinite;
    color: var(--accent-cyan);
  }

  @keyframes blink {
    50% { opacity: 0; }
  }

  .copy-btn {
    position: absolute;
    top: var(--spacing-xs);
    right: var(--spacing-xs);
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.75em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .copy-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-cyan);
  }
</style>
