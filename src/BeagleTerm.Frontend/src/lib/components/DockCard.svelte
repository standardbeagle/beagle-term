<script lang="ts">
  /**
   * One docked process as a live preview: its project first (a tile in the project's own colour, the agent a small tag
   * on it), what it is about, what it is doing and for how long, then its screen. The words are the ones every list uses
   * (process-line.ts). The process-level counterpart to
   * {@link DesktopRow} on the left: a title, a source badge, and a state mark from the same
   * vocabulary, so "what is this thing doing" reads identically whether you are looking at a
   * desktop or at a process inside one.
   *
   * The indicator comes from `resolveActivityState`, the app's one vocabulary for this
   * question, rather than from a private set of status strings. That is the whole point of
   * that module: the three agent chats and the widget panels each grew their own notion of
   * busy/stale/stuck before it existed, and they disagreed.
   */
  import { processTitle } from '$lib/stores/process-title';
  import { isViewProcess, type DesktopProcess } from '$lib/types/desktop';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { checksStore } from '$lib/stores/checks.svelte';
  import { processSuspension } from '$lib/stores/process-suspension.svelte';
  import { processPreview } from '$lib/stores/process-preview.svelte';
  import { previewColor, runStyle, usableRuns } from '$lib/utils/preview-style';
  import StateRing from './StateRing.svelte';
  import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { chatNeedsClock } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import AgentStatsStrip from './AgentStatsStrip.svelte';
  import DockHoverCard from './DockHoverCard.svelte';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { branchWorthSaying, stateText } from '$lib/utils/process-line';
  import { exitWords } from '$lib/utils/run-outcome';
  import { projectFace } from '$lib/utils/project-face';
  import { createHoverCard } from '$lib/utils/hover-card.svelte';
  import { INTERRUPTION_LABEL, processHoverRows, processIdentity, processInBackground, processLineOf, processRingFlow, processRingState, processStateLine } from '$lib/stores/process-identity';
  import { surfaces } from '$lib/stores/surfaces.svelte';
  import { interviewIsLive } from '$lib/stores/interview-popup.svelte';
  import CountMark from './marks/CountMark.svelte';
  import { openMessages, terminalIdsOf } from '$lib/stores/terminal-marks';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { unreadWords } from '$lib/utils/unread-messages';
  import InterviewChip from './surfaces/interview/InterviewChip.svelte';
  import PostMarker from './posts/PostMarker.svelte';
  import { surfaceRoute } from '$lib/utils/post-open';
  import { askingPostsOf } from '$lib/utils/post-placement';
  import { posts } from '$lib/stores/posts.svelte';
  import ActivityBadges from './ActivityBadges.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { markHoverRows, previewScale } from '$lib/utils/dock-tile';
  import { recordLine, rootRecord, showsProgress, stateLabel, taskLines, type ProgramStatusState } from '$lib/terminal/program-status';
  import ChatPlaceChip from './ChatPlaceChip.svelte';
  import { chatPlaces } from '$lib/stores/chat-places.svelte';

  /** A task line's mark, by its record's state (read out as `stateLabel`). */
  const TASK_MARK: Record<ProgramStatusState, string> = { working: '●', blocked: '!', done: '✓', error: '✗', idle: '○' };

  interface Props {
    process: DesktopProcess;
    /** What tells it from another card that reads the same (process-line.ts `tellApart`). */
    twin?: string;
    /** A panel of this command is a tile of its own: the card goes by the program's name (pane-tabs). */
    besidePanels?: boolean;
    /** This process is the desktop's foreground one. */
    isForeground: boolean;
    /** A command is in flight on this process specifically. */
    executing: boolean;
    /** This process's last execution failed. */
    hasError?: boolean;
    collapsed: boolean;
    /**
     * The card's one action — a click, Enter/Space, or the ↗: off the dock, into the front, at the
     * end of the desktop's list. There is no "focus without undocking".
     */
    onUndock: () => void;
    onContextMenu?: (e: MouseEvent) => void;
    /**
     * Clears what is already gone, never a stop: removes the card's process when it has exited or
     * lost its own session, or — for a live process — dismisses the terminals in it a daemon
     * restart took. Absent when there is nothing gone to clear.
     */
    onClear?: () => void;
    /** What `onClear` does, for its tooltip. */
    clearLabel?: string;
    /**
     * Ends a process that is still running, for the × when there is nothing gone to clear — the
     * dock is where processes go to get out of the way, so it must also be where one can be ended.
     * The caller confirms first: this is a stop, unlike `onClear`.
     */
    onShutdown?: () => void;
    /**
     * The chat an `agent` process presents. Its state is the chat's own (the ring the chat shows),
     * and its glance is the agent's latest words rather than a screen: a chat has no terminal.
     */
    chat?: AgentChatSlot;
    /** The desktop the card's process is on, for the hover card. */
    desktopName?: string;
    /** The card is being dragged to a new place: no hover card while it moves. */
    dragging?: boolean;
    /**
     * The dock's roving tab stop: 0 on the card the keyboard is on (DockSidebar's selection), -1
     * on the others, so Tab enters the dock once and the arrows walk it.
     */
    tabIndex?: number;
    /** An element that describes the card beyond its name — the dock's key help (DockSidebar). */
    describedBy?: string;
    /**
     * How the terminal's screen is drawn. `clip` (the default): the bottom rows at a fixed size,
     * clipped to the card. `scaled` (a preview dock column): the whole screen, every row and column,
     * scaled down as one to the card's width — a mid-sized live view, the same for every program.
     */
    screen?: 'clip' | 'scaled';
    /** The card's menu (a ⋯ button and right-click): moving it to another column, and the rest. */
    menuItems?: () => ContextMenuItem[];
  }

  let {
    process,
    twin,
    besidePanels = false,
    isForeground,
    executing,
    hasError = false,
    collapsed,
    onUndock,
    onContextMenu,
    onClear,
    clearLabel = 'Close',
    onShutdown,
    chat,
    desktopName,
    dragging = false,
    tabIndex = 0,
    describedBy,
    screen: screenMode = 'clip',
    menuItems
  }: Props = $props();

  // The scaled screen (a preview column): measured, never guessed from a font metric.
  let viewWidth = $state(0);
  let screenWidth = $state(0);
  let screenHeight = $state(0);
  const scale = $derived(previewScale(viewWidth, screenWidth));

  let menu = $state<{ x: number; y: number; items: ContextMenuItem[] } | null>(null);
  function openMenu(x: number, y: number) {
    if (!menuItems) return;
    hover.cancel();
    menu = { x, y, items: menuItems() };
  }

  /** The one process-name rule: a shell named only after its host shows the host's name now. */

  // A chat's ring can turn stalled with time, so hold the clock while it is mid-turn.
  $effect(() => {
    if (!chat || !chatNeedsClock(chat.session)) return;
    return activityClock.acquire();
  });

  /** The agent's latest words, last lines first-to-last: the chat's equivalent of a screen tail. */
  const chatLines = $derived.by(() => {
    if (!chat) return [];
    const text = (chat.session.lastResponse || '').trim();
    return text ? text.split('\n').map((l) => l.trimEnd()).filter((l) => l !== '').slice(-3) : [];
  });

  /**
   * `lastActivityAt` is only consulted while busy, and a process carries no per-output
   * timestamp, so `now` is passed for it: this card can report working, ready, disconnected
   * — but never `stalled`. Reporting a stall we cannot actually measure would be worse than
   * not reporting one, since `stalled` is precisely the state a user acts on.
   */
  /**
   * An interruption under this process — a pane whose session the daemon restart took, or that
   * another window holds. The card is the one place a docked (hidden) process is visible, so a
   * loss that only rendered in the pane was invisible for exactly the processes in the dock.
   */
  const interrupted = $derived(interruptions.forOwner(process.id));

  /**
   * The daemon's classification of this terminal, when it has one: it reads the live screen, so it
   * can see a permission prompt in a pane nobody is looking at. Absent for an older daemon or a
   * program it does not recognise — that is "unknown", and the card then behaves as it always did.
   */
  const daemonActivity = $derived(processActivity.get(process.daemonProcessId ?? process.id));
  const waitingOnUser = $derived(daemonActivity?.state === 'needs-input');

  /**
   * Ctrl+Z stopped it (the daemon's job-control parent saw the stop). It is not working and not
   * asking anything — it is waiting to be brought back, which Restore does (`fg`).
   */
  const suspended = $derived(
    process.state !== 'exited' && processSuspension.isSuspended(process.daemonProcessId)
  );

  /**
   * What the program itself says (OSC / hook): a status line and progress. Shown instead of the cwd,
   * because "what is it doing" beats "where is it" once the program has said.
   */
  /**
   * The program's own status records (OSC 7501, program-status.ts): the root record speaks for the program —
   * its title and message are the status line, its progress the bar — and the child records are task lines.
   * A program that sends none keeps the older status line and progress (`BeagleStatus`, `OSC 9;4`, RPC).
   */
  const statusRoot = $derived(rootRecord(daemonActivity?.programStatus));
  const tasks = $derived(taskLines(daemonActivity?.programStatus));
  const status = $derived.by(() => {
    if (!statusRoot) return daemonActivity?.status;
    const line = recordLine(statusRoot);
    return statusRoot.title && statusRoot.msg ? `${statusRoot.title} — ${statusRoot.msg}` : line ?? daemonActivity?.status;
  });
  /** The tab's builds/tests/lints in one line (`build ✓ · test 2✗`), from the daemon's checks. */
  const checksSummary = $derived(checksStore.summaryFor([process.sessionManagerId], [process.daemonProcessId]));
  const progress = $derived(statusRoot ? (showsProgress(statusRoot) ? statusRoot.progress : undefined) : daemonActivity?.progress);
  /** The program's own status badges (`key=value`), pressable when they carry an action. Not attention. */
  const badges = $derived(
    (daemonActivity?.badges ?? []).map((b) => ({
      ...b,
      processId: process.daemonProcessId ?? process.id,
      sessionManagerId: process.sessionManagerId
    }))
  );
  const progressState = $derived(
    statusRoot
      ? showsProgress(statusRoot) ? (statusRoot.progress !== undefined ? 'normal' : 'indeterminate') : undefined
      : daemonActivity?.progressState
  );

  /**
   * The mini terminal: the last screen lines, pulled from the daemon while this card is on the
   * expanded rail and its process is alive. Plain text, no xterm — the card is a glance, and the
   * tile itself is one click away.
   */
  const previewId = $derived(process.daemonProcessId ?? process.id);
  const preview = $derived(processPreview.get(previewId));
  const showPreview = $derived(!collapsed && process.state !== 'exited');

  // The miniature is only drawn for a screen the daemon described; anything else keeps the plain
  // tail. It is NEVER scaled to the terminal's width: a 200-column terminal shrunk into a ~250px card
  // is ~1px text. The text stays at the card's readable size and the card clips the columns that do
  // not fit (the left-hand edge, where lines start), so nothing is wider than the card.
  const miniature = $derived.by(() => {
    const s = preview?.screen;
    if (!s || !(s.cols > 0) || !(s.rows > 0) || s.lines.length !== s.rows) return null;
    // Styled runs only when they describe every row; otherwise the plain lines are drawn, as for a
    // daemon that predates colour. The program's own default fg/bg (OSC 10/11) win over the theme's.
    const fg = previewColor(s.fg);
    const bg = previewColor(s.bg);
    return {
      ...s,
      runs: usableRuns(s.runs, s.rows),
      fg,
      bg,
      defaults: { fg: fg ?? 'currentColor', bg: bg ?? 'var(--term-bg, #000)' }
    };
  });
  $effect(() => {
    // A chat and a page have no daemon screen to poll.
    if (!showPreview || isViewProcess(process)) return;
    return processPreview.watch(previewId, process.sessionManagerId);
  });

  // The one process-state rule, shared with the process's pane and its rail row (process-identity.ts).
  const ringState = $derived(processRingState(process, { chat, executing }));
  /** Whether the working light turns: while the terminal's activity flows (activity-flow.svelte.ts). */
  const ringFlow = $derived(processRingFlow(process, ringState));

  const sourceKind = $derived(process.source?.kind ?? 'local');

  // ── Who it is and what it is on: the one derivation the rail row also reads (process-identity.ts).
  const identity = $derived(processIdentity(process, chat, { besidePanels }));
  const line = $derived(processLineOf(process, chat, { besidePanels }));
  const displayName = $derived(process.type === 'agent' ? line.about ?? line.lead : processTitle(process));
  const face = $derived(line.leadIsProject ? projectFace(line.lead) : null);
  const branch = $derived(twin ?? branchWorthSaying(line.branch));
  $effect(() => humanClock.acquire());
  const stateSaid = $derived(processStateLine(process, ringState, humanClock.now));
  const chatPlace = $derived(chat ? chatPlaces.get(chat.session.sessionId) : null);

  // ── The hover card (hover-card.svelte.ts, shared with the rail row) ──────────────────────────
  let cardEl = $state<HTMLElement | undefined>(undefined);
  // Brief first (the why-line at ~100 ms), the whole card once the pointer rests.
  const hover = createHoverCard(() => cardEl, 'dock-hover', { brief: true });
  /** Is it stuck, and on what — the daemon's answer (ActivityWhy), for the hover's first line and the age. */
  const why = $derived(daemonActivity?.why);
  // A drag moves the card under the pointer: never show details over it.
  $effect(() => {
    if (dragging) hover.cancel();
  });

  /** Messages its terminals' agents have not read (the daemon's count). */
  const mailIds = $derived(terminalIdsOf(process));
  const unread = $derived(processMessages.unread(mailIds));
  const hoverRows = $derived(
    hover.open
      ? [...processHoverRows(process, { identity, state: ringState, chat, desktopName }), ...markHoverRows({ unread })]
      : []
  );

  const accessibleName = $derived(
    `${identity.who}: ${line.lead}${branch ? `, ${branch}` : ''} — ${ACTIVITY_STATE_LABEL[ringState]}${line.about ? `; ${line.about}` : ''}${unread ? `, ${unreadWords(unread)}` : ''}`
  );

  /**
   * Interviews this process asked: a docked agent's questions are answered from here too. The button
   * opens the window's interview popup; it sits in the card's own row, never in the miniature (which
   * is pointer-events:none).
   */
  const interviews = $derived(
    surfaces.forProcess(process.id, undefined, process.daemonProcessId, { includeAnswered: true })
      .filter((s) => interviewIsLive(s) && surfaceRoute(s) !== 'post')
  );
  /** What this process asks the user, as posts: a marker that opens the post column (never the post here). */
  const asksPosts = $derived(askingPostsOf(posts.all, [process.daemonProcessId]).length > 0);

  function onFocusIn(e: FocusEvent) {
    // Keyboard focus only: a click focuses the card too, and must not open details under the pointer.
    if (e.target === cardEl && cardEl?.matches(':focus-visible')) hover.enter('focus');
  }
</script>

<div
  class="dock-card"
  data-testid="dock-card"
  data-state={ringState}
  data-view={screenMode === 'scaled' ? 'preview' : null}
  data-process-type={process.type}
  data-process-id={process.id}
  class:foreground={isForeground}
  class:collapsed
  class:has-error={hasError}
  class:exited={process.state === 'exited'}
  class:interrupted={!!interrupted}
  class:agent={identity.color !== null}
  data-interrupted={interrupted ?? null}
  data-agent={identity.agent}
  data-lead-kind={identity.leadKind}
  style:--agent-color={identity.color}
  style:--project-color={face?.color ?? null}
  role="button"
  tabindex={tabIndex}
  aria-label={accessibleName}
  aria-describedby={[hover.open ? hover.id : null, describedBy ?? null].filter(Boolean).join(' ') || undefined}
  bind:this={cardEl}
  onclick={onUndock}
  onkeydown={(e) => {
    if (e.key === 'Escape' && hover.open) {
      // Not marked handled: the dock's own Esc (DockSidebar, leave) still takes the keyboard back,
      // and leaving the card would close the details anyway.
      hover.cancel();
      return;
    }
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      onUndock();
    }
  }}
  oncontextmenu={(e) => {
    hover.cancel();
    if (menuItems) {
      e.preventDefault();
      // The menu key fires this at (0, 0): open by the card instead.
      const r = e.clientX === 0 && e.clientY === 0 ? cardEl?.getBoundingClientRect() : undefined;
      openMenu(r ? r.left + 12 : e.clientX, r ? r.top + 12 : e.clientY);
      return;
    }
    onContextMenu?.(e);
  }}
  onpointerenter={(e) => hover.pointerEnter(e)}
  onpointerleave={() => hover.leave('anchor')}
  onpointerdown={() => hover.cancel()}
  onfocusin={onFocusIn}
  onfocusout={() => hover.leave('focus')}
>
  <StateRing state={ringState} background={ringState === 'working' && processInBackground(process)} flow={ringFlow} body announce={false} tooltip={false} />
  {#if collapsed}
    <span class="corner"><CountMark kind="message" size="small" count={unread} label={unreadWords(unread)}
      onopen={(el) => { hover.cancel(); openMessages(mailIds, displayName, el); }} /></span>
  {/if}

  <!-- Whose work it is: the project's letters in its colour; who does it is the tag on the corner (dock-identity.ts). -->
  <span class="dock-tile" class:project={!!face} data-testid="dock-project" data-mark={face?.mark ?? identity.mark} aria-hidden="true">
    <span
      class="dock-mark"
      class:only={!face}
      data-testid="dock-mark"
      data-agent={identity.agent}
      data-mark={identity.mark}
      data-kind={process.type === 'agent' ? 'agent' : process.type === 'browser' ? 'browser' : process.type === 'viewer' ? 'viewer' : sourceKind}
    ></span>
  </span>

  {#if !collapsed}
    <span class="dock-body">
      <span class="dock-head">
        <span class="dock-name" data-testid="dock-lead">{line.lead}</span>
        {#if sourceKind !== 'local'}
          <span class="dock-host" data-testid="dock-host" data-kind={sourceKind}>{sourceKind === 'workspace' ? 'ssh' : sourceKind}</span>
        {/if}
        <CountMark kind="message" size="small" count={unread} label={unreadWords(unread)}
          onopen={(el) => { hover.cancel(); openMessages(mailIds, displayName, el); }} />
        {#if process.state !== 'exited' && !isViewProcess(process)}
          <span class="dock-state" data-testid="dock-state" data-tone={stateSaid.tone}>{stateText(stateSaid)}</span>
        {/if}
      </span>
      {#if chatPlace}
        <!-- An agent chat's place, as its daemon reads it (§6.3): branch and git state in one line. -->
        <span class="dock-sub" data-testid="dock-sub">
          {#if line.about}<span class="dock-task">{line.about}</span>{/if}
          <ChatPlaceChip place={chatPlace} compact />
        </span>
      {:else if line.about || branch || stateSaid.estimate}
        <span class="dock-sub" data-testid="dock-sub">
          {#if line.about && !(line.untitled && branch)}<span class="dock-task">{line.about}</span>{/if}
          {#if branch}<span class="dock-branch" data-testid="dock-branch">{branch}</span>{/if}
          {#if stateSaid.estimate}<span class="dock-eta" data-testid="dock-estimate" title={why?.estimate?.basis}>{stateSaid.estimate}</span>{/if}
        </span>
      {/if}
      {#if process.type === 'browser'}
        <!-- A page's card: its title is the lead; its address is what the miniature is for a terminal. -->
        <span class="dock-detail browser-url" data-testid="dock-browser-url" title={process.command}>{process.command}</span>
      {:else if process.type === 'viewer'}
        <!-- A viewer's card: the file's name is the lead; its path is under it. -->
        <span class="dock-detail browser-url" data-testid="dock-viewer-path" title={process.command}>{process.command}</span>
      {:else if process.type === 'agent'}
        {#if !chat}
          <span class="dock-detail">chat not attached</span>
        {:else if chat.session.status}
          <span class="dock-detail status" title={chat.session.status}>{chat.session.status}</span>
        {/if}
        {#if chat}
          <AgentStatsStrip stats={chat.session.stats} compact />
        {/if}
      {:else if interrupted}
        <span class="dock-detail interrupted">{INTERRUPTION_LABEL[interrupted] ?? interrupted}</span>
      {:else if waitingOnUser && daemonActivity?.evidence}
        <span class="dock-detail waiting" title={daemonActivity.evidence}>{daemonActivity.evidence}</span>
      {:else if suspended}
        <span class="dock-detail suspended" data-testid="dock-suspended">suspended — restore to resume</span>
      {:else if process.state === 'exited'}
        <span class="dock-detail">{exitWords(process.exitCode, process.exitOutcome)}</span>
      {:else if status}
        <span class="dock-detail status" title={status}>{status}</span>
      {:else if daemonActivity?.inferred}
        <!-- A model's guess from the screen (the daemon's state summarizer): marked as one, never the state. -->
        <span class="dock-detail inferred" data-testid="dock-inferred"
          title={`Inferred from the screen by ${daemonActivity.inferred.model || 'a model'} — not the program's own report`}
        >≈ {daemonActivity.inferred.title}<span class="inferred-mark"> · inferred</span></span>
      {:else if process.source?.cwd && identity.leadKind !== 'project'}
        <span class="dock-detail">{process.source.cwd}</span>
      {/if}
      {#if checksSummary}
        <span class="dock-detail checks" data-testid="dock-checks" title="Builds, tests and lints in this tab">{checksSummary}</span>
      {/if}
      {#if badges.length > 0 && process.state !== 'exited'}
        <ActivityBadges {badges} />
      {/if}
    </span>

    <!--
      The ↗ does what a click on the card does — undock, to the front, at the end of the desktop's
      list. It stays as the visible sign that a click brings the process back. There is no "look
      without undocking": that showed a docked process in front behind its own card, and a stale
      one of those outlived the reconnect that replaced its session.
    -->
    <span class="dock-acts" class:suspended>
    <button
      type="button"
      class="dock-restore"
      class:suspended
      title={suspended ? 'Resume (fg) and restore to desktop' : 'Restore to desktop'}
      aria-label={suspended ? `Resume ${displayName}` : `Restore ${displayName} to desktop`}
      onclick={(e) => {
        e.stopPropagation();
        onUndock();
      }}
    >&#8599;</button>
    {#if menuItems}
      <button
        type="button"
        class="dock-menu"
        data-testid="dock-tile-menu"
        title="Move to another column, and more"
        aria-label={`${displayName}: menu`}
        aria-haspopup="menu"
        onclick={(e) => {
          e.stopPropagation();
          const r = (e.currentTarget as HTMLElement).getBoundingClientRect();
          openMenu(r.left, r.bottom + 2);
        }}
        onkeydown={(e) => e.stopPropagation()}
      >&#8943;</button>
    {/if}
    {#if onClear}
      <button
        type="button"
        class="dock-clear"
        data-testid="dock-clear"
        title={clearLabel}
        aria-label={`${clearLabel}: ${displayName}`}
        onclick={(e) => {
          e.stopPropagation();
          onClear();
        }}
      >&#215;</button>
    {:else if onShutdown}
      <button
        type="button"
        class="dock-clear"
        data-testid="dock-shutdown"
        title="Shut down — end this process and remove it from the desktop"
        aria-label={`Shut down ${displayName}`}
        onclick={(e) => {
          e.stopPropagation();
          onShutdown();
        }}
      >&#215;</button>
    {/if}
    </span>
  {/if}

  {#if !collapsed && (interviews.length > 0 || asksPosts)}
    <div class="dock-chips" data-testid="dock-interviews">
      <PostMarker owners={[process.daemonProcessId]} compact />
      {#each interviews as s (s.sessionManagerId + s.id)}
        <InterviewChip surface={s} compact />
      {/each}
    </div>
  {/if}

  {#if !collapsed && process.state !== 'exited' && tasks.lines.length > 0}
    <!-- The program's child status records (OSC 7501 ids): one line each, its state as a mark. Untrusted text. -->
    <ul class="dock-tasks" data-testid="dock-tasks" aria-label={`${displayName} tasks`}>
      {#each tasks.lines as t (t.key)}
        <li class="dock-task-line" data-state={t.record.state} data-testid="dock-task" style:padding-left={`${(t.depth - 1) * 8}px`}>
          <span class="dock-task-mark" aria-hidden="true">{TASK_MARK[t.record.state]}</span>
          <span class="dock-task-label" title={t.record.app ? `${t.label} (${t.record.app})` : t.label}>{t.label}</span>
          <span class="sr-only">{stateLabel(t.record)}</span>
          {#if t.record.state === 'working' && t.record.progress !== undefined}
            <span class="dock-task-pct" aria-hidden="true">{t.record.progress}%</span>
          {/if}
          {#if t.detail}<span class="dock-task-detail" title={t.detail}>{t.detail}</span>{/if}
        </li>
      {/each}
      {#if tasks.more > 0}
        <li class="dock-task-more" data-testid="dock-task-more">+{tasks.more} more</li>
      {/if}
    </ul>
  {/if}

  <!--
    A bar only when it says something the ring does not: a percentage, or an error. "Busy, no
    percentage" is what the ring's running light already shows, and a sliding bar on top of it was
    motion for nothing on every busy card. A static bar never moves; only its width changes.
  -->
  {#if showPreview && progressState && progressState !== 'clear' && (progress !== undefined || progressState === 'error')}
    <div
      class="dock-progress"
      class:error={progressState === 'error'}
      role="progressbar"
      aria-label={`${displayName} progress`}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={progress}
    >
      <span class="dock-progress-fill" style:width={progress !== undefined ? `${progress}%` : '100%'}></span>
    </div>
  {/if}

  {#if showPreview && chatLines.length > 0}
    <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{chatLines.join('\n')}</pre>
  {:else if showPreview && !isViewProcess(process) && preview && preview.lines.some((l) => l.trim() !== '')}
    {#if miniature && screenMode === 'scaled'}
      <!-- The whole screen at the terminal's own geometry, scaled as one to the card's width. -->
      <div class="dock-view" aria-hidden="true" data-testid="dock-view" bind:clientWidth={viewWidth}
        style:height={screenHeight ? `${Math.ceil(screenHeight * scale)}px` : null}
        style:background-color={miniature.bg}>
        <div
          class="dock-screen"
          data-testid="dock-mini"
          data-cols={miniature.cols}
          data-rows={miniature.rows}
          bind:offsetWidth={screenWidth}
          bind:offsetHeight={screenHeight}
          style:color={miniature.fg}
          style:width="{miniature.cols}ch"
          style:transform="scale({scale})"
        ><pre class="dock-screen-rows" data-testid="dock-preview">{#if miniature.runs}{#each miniature.runs as row, i}{#each row as run}<span style={runStyle(run, miniature.defaults)}>{run.t}</span>{/each}{#if i < miniature.runs.length - 1}{'\n'}{/if}{/each}{:else}{miniature.lines.join('\n')}{/if}</pre></div>
      </div>
    {:else if miniature}
      <!--
        The panel's rows at a fixed, readable size, clipped to the card's width: the card never
        scrolls sideways and never scales a wide terminal down to illegibility. The bottom rows
        (where the prompt is) win when the card is shorter than the screen.
      -->
      <div
        class="dock-mini"
        aria-hidden="true"
        data-testid="dock-mini"
        data-cols={miniature.cols}
        style:background-color={miniature.bg}
      >
        <pre
          class="dock-preview dock-preview-mini"
          data-testid="dock-preview"
          style:color={miniature.fg}
        >{#if miniature.runs}{#each miniature.runs as row, i}{#each row as run}<span style={runStyle(run, miniature.defaults)}>{run.t}</span>{/each}{#if i < miniature.runs.length - 1}{'\n'}{/if}{/each}{:else}{miniature.lines.join('\n')}{/if}</pre>
      </div>
    {:else}
      <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{preview.lines.join('\n')}</pre>
    {/if}
  {/if}

  <span class="sr-only" role="status">{identity.who}, {line.lead}: {ACTIVITY_STATE_LABEL[ringState]}</span>
</div>

{#if menu}
  <ContextMenu items={menu.items} x={menu.x} y={menu.y} label={`${displayName} menu`} onClose={() => { menu = null; }} />
{/if}

{#if hover.open}
  <DockHoverCard
    id={hover.id}
    {identity}
    activity={ringState}
    rows={hoverRows}
    anchor={hover.anchor}
    {why}
    full={hover.full}
    onEnter={() => hover.enter('card')}
    onLeave={() => hover.leave('card')}
  />
{/if}

<style>
  /* A collapsed card is its ring and mark: the messages mark takes the corner, over nothing that moves. */
  .corner { position: absolute; top: 0; right: 0; z-index: 6; display: flex; }

  .dock-card {
    position: relative; /* StateRing anchors to this */
    /* The ring's light is drawn behind the content, under a copy of this background (StateRing `body`). */
    isolation: isolate;
    --ring-body: var(--bg-primary);
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 6px);
    padding: 6px 8px;
    border-radius: 8px;
    background-color: var(--ring-body);
    border: 1px solid var(--border-color);
    cursor: pointer;
    user-select: none;
    overflow: hidden;
    flex-wrap: wrap; /* the mini terminal and progress bar take a full row below the header */
  }

  .dock-card {
    transition: background-color 0.15s ease, border-color 0.2s ease, box-shadow 0.2s ease,
      transform 0.12s ease, opacity 0.2s ease;
  }

  .dock-card:hover {
    --ring-body: var(--bg-hover, var(--bg-secondary));
  }

  /* Pressed: a small give under the finger or pointer, before the click or the drag. */
  .dock-card:active {
    transform: scale(0.985);
  }

  /* Selected (the desktop's foreground process): the accent border, with a soft glow that eases in. */
  /* Waiting on the user: the card says so with its edge and a tint of the needs colour, as the docs site's
     "needs you" card does, beside the ring. The needs colour, not the accent: the accent means working. */
  .dock-card[data-state='needs-input']:not(.foreground) {
    border-color: var(--st-needs);
    --ring-body: color-mix(in srgb, var(--st-needs) 8%, var(--bg-primary));
  }

  .dock-card.foreground {
    border-color: var(--accent, #4a9eff);
    box-shadow: 0 0 0 1px var(--accent, #4a9eff), 0 0 10px -2px var(--accent, #4a9eff);
  }

  .dock-card:focus-visible {
    outline: none;
    box-shadow: 0 0 0 2px var(--accent, #4a9eff);
  }

  @media (prefers-reduced-motion: reduce) {
    .dock-card { transition: none; }
    .dock-card:active { transform: none; }
  }

  .dock-card.exited {
    opacity: 0.65;
  }

  .dock-card.interrupted {
    border-left: 2px dashed var(--fg-muted, currentColor);
  }

  .dock-detail.waiting {
    opacity: 1;
    color: var(--tx-needs);
  }

  .dock-detail.interrupted {
    opacity: 0.9;
    color: var(--accent-yellow, inherit);
  }

  .dock-detail.status {
    opacity: 0.85;
  }

  /* A guess, not the program's word: quieter and slanted, and says so in words (the mark), not only in style. */
  .dock-detail.inferred {
    opacity: 0.7;
    font-style: italic;
  }

  .dock-detail.inferred .inferred-mark {
    opacity: 0.8;
  }

  .dock-tasks {
    flex: 1 1 100%;
    min-width: 0;
    margin: 0;
    padding: 0 2px;
    list-style: none;
    font-size: 11px;
    line-height: 1.35;
  }

  .dock-task-line {
    display: flex;
    gap: 4px;
    min-width: 0;
    white-space: nowrap;
  }

  .dock-task-mark {
    flex: none;
    width: 1em;
    text-align: center;
  }

  .dock-task-line[data-state='blocked'] .dock-task-mark {
    color: var(--accent-yellow, inherit);
  }

  .dock-task-line[data-state='error'] .dock-task-mark {
    color: var(--accent-red, inherit);
  }

  .dock-task-line[data-state='done'] .dock-task-mark {
    color: var(--accent-green, inherit);
  }

  .dock-task-label {
    flex: none;
    max-width: 50%;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-task-pct,
  .dock-task-detail,
  .dock-task-more {
    opacity: 0.7;
  }

  .dock-task-detail {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-preview {
    flex: 1 1 100%;
    margin: 0;
    padding: 4px 6px;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
    color: var(--term-fg, inherit);
    font-family: var(--font-mono, monospace);
    font-size: 9px;
    line-height: 1.25;
    white-space: pre;
    overflow: hidden; /* a glance, not a viewport: the line is cut, never wrapped */
    text-overflow: clip;
    max-height: calc(4 * 1.25em + 8px);
    opacity: 0.9;
    pointer-events: none;
  }

  /* The miniature's frame: exactly the card's width, so a wide terminal is clipped, never scaled or scrolled. */
  .dock-mini {
    flex: 1 1 100%;
    min-width: 0;
    max-width: 100%;
    max-height: 220px;
    display: flex;
    flex-direction: column;
    justify-content: flex-end; /* a short card keeps the bottom rows */
    overflow: hidden;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
  }

  .dock-preview-mini {
    flex: none;
    padding: 0 6px;
    max-height: none;
    max-width: 100%;
    border-radius: 0;
    line-height: 1.2;
    background: transparent;
  }

  .dock-progress {
    flex: 1 1 100%;
    height: 3px;
    border-radius: 2px;
    background-color: var(--border-color);
    overflow: hidden;
  }

  .dock-progress-fill {
    display: block;
    height: 100%;
    background-color: var(--accent, #4a9eff);
    transition: width 0.3s ease;
  }

  .dock-progress.error .dock-progress-fill {
    background-color: var(--accent-red, #e5534b);
  }


  .dock-card.collapsed {
    justify-content: center;
    padding: 6px 0;
  }

  /* Whose work it is, in the project's colour: the first thing to find a card by. */
  .dock-tile {
    position: relative;
    flex-shrink: 0;
    align-self: flex-start;
    width: 30px;
    height: 30px;
    border-radius: 7px;
    display: grid;
    place-items: center;
    background: color-mix(in srgb, var(--project-color, var(--text-muted)) 26%, var(--bg-primary));
    box-shadow: inset 0 0 0 1px color-mix(in srgb, var(--project-color, var(--text-muted)) 60%, transparent);
    color: var(--text-primary);
    font-size: 12px;
    font-weight: 700;
    line-height: 1;
  }

  .dock-tile::before { content: attr(data-mark); }

  /* Who does it: small, and neutral, so the project's colour is the only one on the card. */
  .dock-mark {
    position: absolute;
    right: -5px;
    bottom: -5px;
    min-width: 15px;
    height: 13px;
    padding: 0 2px;
    border-radius: 4px;
    display: grid;
    place-items: center;
    box-sizing: border-box;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--ring-body);
    color: var(--text-muted);
    font-size: 8px;
    font-weight: 700;
    line-height: 1;
  }

  .dock-mark::before { content: attr(data-mark); }

  /* Without a project the tile is the program's own mark, said once. */
  .dock-mark.only { visibility: hidden; }

  .dock-body {
    display: flex;
    flex-direction: column;
    min-width: 0; /* lets the children actually ellipsize */
    flex: 1;
  }

  .dock-head {
    display: flex;
    align-items: baseline;
    gap: 5px;
    min-width: 0;
  }

  .dock-head :global(.count-mark) { margin: -1px 0 -1px auto; }

  .dock-name {
    font-size: var(--fs-title);
    font-weight: 650;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }

  /* What it is doing, at the line's end. Only what needs the user is coloured. */
  .dock-state {
    flex: none;
    margin-left: auto;
    font-size: var(--fs-label);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
    color: var(--text-muted);
  }

  .dock-state[data-tone='needs'] { color: var(--tx-needs); font-weight: 600; }
  .dock-head :global(.count-mark + .dock-state) { margin-left: 0; }

  .dock-eta {
    flex: none;
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .dock-host {
    flex: none;
    font-size: 9px;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    padding: 0 3px;
    border-radius: 3px;
    border: 1px solid var(--border-color);
    opacity: 0.75;
  }

  .dock-sub {
    display: flex;
    gap: 6px;
    min-width: 0;
    font-size: var(--fs-meta);
    white-space: nowrap;
    overflow: hidden;
  }

  .dock-branch {
    /* Gives way before the title does. */
    flex: 0 1000 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    font-family: var(--font-mono, monospace);
    color: var(--text-muted, inherit);
  }

  .dock-branch::before {
    content: '⎇ ';
    opacity: 0.8;
  }

  .dock-task {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--text-muted);
  }

  .dock-detail {
    font-size: 10px;
    opacity: 0.6;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-chips {
    flex: 1 1 100%;
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    min-width: 0;
  }

  /* The card's acts, over its top right corner: there while the pointer or the keyboard is on it (a touch screen has
     neither, so there they stay). At rest the corner says what it is doing. */
  .dock-acts {
    position: absolute;
    top: 4px;
    right: 4px;
    z-index: 5;
    display: flex;
    border-radius: 5px;
    background: var(--ring-body);
    opacity: 0;
  }

  .dock-card:hover .dock-acts,
  .dock-card:focus-visible .dock-acts,
  .dock-acts:focus-within,
  .dock-acts.suspended { opacity: 1; }

  @media (hover: none) {
    .dock-acts { position: static; order: 1; opacity: 1; }
  }

  .dock-restore {
    flex-shrink: 0;
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0.8;
    padding: 0 2px;
    font-size: 12px;
  }

  .dock-clear {
    flex-shrink: 0;
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0.6;
    padding: 0 2px;
    font-size: 13px;
  }

  .dock-clear:hover,
  .dock-clear:focus-visible {
    opacity: 1;
    color: var(--intent-error, inherit);
  }

  .dock-menu {
    flex-shrink: 0;
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0.6;
    padding: 0 2px;
    font-size: 13px;
  }

  .dock-menu:hover,
  .dock-menu:focus-visible { opacity: 1; }

  /* A preview column's screen: a frame exactly the card's width, the screen scaled into it. */
  .dock-view {
    flex: 1 1 100%;
    position: relative;
    min-width: 0;
    min-height: 24px;
    overflow: hidden;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
    pointer-events: none;
  }

  .dock-screen {
    position: absolute;
    top: 0;
    left: 0;
    transform-origin: top left;
    font-family: var(--font-mono, monospace);
    font-size: 12px;
    line-height: 1.2;
  }

  .dock-screen-rows {
    margin: 0;
    font: inherit;
    white-space: pre;
  }

  .dock-detail.suspended {
    opacity: 0.9;
    font-style: italic;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }
</style>
