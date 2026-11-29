<script lang="ts">
  /**
   * One docked process on the right rail — the process-level counterpart to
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
  import type { DesktopProcess } from '$lib/types/desktop';
  import { resolveActivityState, ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { isBlockedBy } from '$lib/utils/rail-nodes';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { formatUserVars } from '$lib/terminal/user-vars';
  import { processSuspension } from '$lib/stores/process-suspension.svelte';
  import { processPreview } from '$lib/stores/process-preview.svelte';
  import { previewColor, runStyle, usableRuns } from '$lib/utils/preview-style';
  import StateRing from './StateRing.svelte';
  import type { AgentChatSlot } from '$lib/stores/desktop-overlay.svelte';
  import { chatActivityState, chatNeedsClock } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import AgentStatsStrip from './AgentStatsStrip.svelte';

  interface Props {
    process: DesktopProcess;
    /** This process is the desktop's foreground one. */
    isForeground: boolean;
    /** A command is in flight on this process specifically. */
    executing: boolean;
    /** This process's last execution failed. */
    hasError?: boolean;
    collapsed: boolean;
    /** Bring it back into the desktop. */
    onRestore: () => void;
    /** Focus it without undocking. */
    onActivate: () => void;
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
  }

  let {
    process,
    isForeground,
    executing,
    hasError = false,
    collapsed,
    onRestore,
    onActivate,
    onContextMenu,
    onClear,
    clearLabel = 'Close',
    onShutdown,
    chat
  }: Props = $props();

  /** The one process-name rule: a shell named only after its host shows the host's name now. */
  const displayName = $derived(processTitle(process));

  // A chat's ring can turn stalled with time, so hold the clock while it is mid-turn.
  $effect(() => {
    if (!chat || !chatNeedsClock(chat.session)) return;
    return activityClock.acquire();
  });

  const AGENT_GLYPH: Record<string, string> = { claude: 'C', copilot: 'P', acp: 'A' };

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
  const status = $derived(daemonActivity?.status);
  const progress = $derived(daemonActivity?.progress);
  const progressState = $derived(daemonActivity?.progressState);

  /**
   * The mini terminal: the last screen lines, pulled from the daemon while this card is on the
   * expanded rail and its process is alive. Plain text, no xterm — the card is a glance, and the
   * tile itself is one click away.
   */
  const previewId = $derived(process.daemonProcessId ?? process.id);
  const preview = $derived(processPreview.get(previewId));
  const showPreview = $derived(!collapsed && process.state !== 'exited');

  // Monospace cell proportions (advance ≈ 0.6em, line ≈ 1.2em): what lets the box be sized from the
  // terminal's cols x rows before any text is laid out. The miniature is only drawn for a screen the
  // daemon described; anything else keeps the plain tail.
  const MINI_CHAR_W = 0.6;
  const MINI_LINE_H = 1.2;
  const MINI_MAX_HEIGHT_PX = 220;
  const miniature = $derived.by(() => {
    const s = preview?.screen;
    if (!s || !(s.cols > 0) || !(s.rows > 0) || s.lines.length !== s.rows) return null;
    // Styled runs only when they describe every row; otherwise the plain lines are drawn, as for a
    // daemon that predates colour. The program's own default fg/bg (OSC 10/11) win over the theme's.
    const fg = previewColor(s.fg);
    const bg = previewColor(s.bg);
    return {
      ...s,
      ratio: (s.cols * MINI_CHAR_W) / (s.rows * MINI_LINE_H),
      runs: usableRuns(s.runs, s.rows),
      fg,
      bg,
      defaults: { fg: fg ?? 'currentColor', bg: bg ?? 'var(--term-bg, #000)' }
    };
  });
  $effect(() => {
    // A chat has no daemon screen to poll.
    if (!showPreview || process.type === 'agent') return;
    return processPreview.watch(previewId, process.sessionManagerId);
  });

  const state = $derived(
    chat
      ? chatActivityState(chat.session, activityClock.now)
      : process.type === 'agent'
        // An agent process whose chat is not attached (not restored yet, or could not be).
        ? 'disconnected'
        : interrupted === 'daemon-restarted'
      // The pane's session is gone; the only act is to dismiss it. Disconnected, like a dead
      // transport, because that is what it is from the user's side.
      ? 'disconnected'
      // The rail's predicate (spec v11 §2.3): a session held in another window waits on a decision
      // (Take over); an UNVERIFIED one is not blocked — it is very likely still running, and its
      // act is Retry, which the detail line names. It no longer reads as needs-input.
      : resolveActivityState({
            connected: process.state !== 'exited',
            busy: !suspended && interrupted !== 'unverified' && (executing || daemonActivity?.state === 'working'),
            blockedOnUser: isBlockedBy({ activity: daemonActivity?.state, interruption: interrupted }),
            lastActivityAt: Date.now(),
            now: Date.now()
          })
  );

  const INTERRUPTION_LABEL: Record<string, string> = {
    'daemon-restarted': 'session lost',
    'held-elsewhere': 'held elsewhere',
    unverified: "can't verify — may still be running"
  };

  const sourceKind = $derived(process.source?.kind ?? 'local');

  const SOURCE_GLYPH: Record<string, string> = {
    local: '■',
    wsl: 'W',
    ssh: 'S',
    workspace: 'S',
    docker: 'D'
  };

  const title = $derived(
    `${displayName}${process.command && process.type !== 'agent' ? ` — ${process.command}` : ''}` +
      `\n${ACTIVITY_STATE_LABEL[state]}` +
      (interrupted ? ` — ${INTERRUPTION_LABEL[interrupted] ?? interrupted}` : '') +
      (suspended ? ' — suspended (Ctrl+Z); restore to resume' : '') +
      (waitingOnUser && daemonActivity?.evidence ? `\n${daemonActivity.evidence}` : '') +
      (process.state === 'exited' && process.exitCode !== undefined
        ? ` (exit ${process.exitCode})`
        : '') +
      // What the program's shell integration published (OSC 1337 SetUserVar, kept by the daemon):
      // plain text in the tooltip, bounded, never a link or an action.
      formatUserVars(daemonActivity?.userVars, 8).map((line) => `\n${line}`).join('')
  );
</script>

<div
  class="dock-card"
  data-testid="dock-card"
  data-process-type={process.type}
  data-process-id={process.id}
  class:foreground={isForeground}
  class:collapsed
  class:has-error={hasError}
  class:exited={process.state === 'exited'}
  class:interrupted={!!interrupted}
  data-interrupted={interrupted ?? null}
  role="button"
  tabindex="0"
  {title}
  onclick={onActivate}
  ondblclick={onRestore}
  onkeydown={(e) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      onActivate();
    }
  }}
  oncontextmenu={(e) => onContextMenu?.(e)}
>
  <StateRing {state} announce={false} />

  {#if process.type === 'agent'}
    <span class="dock-source" data-kind="agent">{AGENT_GLYPH[process.agentKind ?? ''] ?? '◆'}</span>
  {:else}
    <span class="dock-source" data-kind={sourceKind}>{SOURCE_GLYPH[sourceKind] ?? '■'}</span>
  {/if}

  {#if !collapsed}
    <span class="dock-body">
      <span class="dock-name">{displayName}</span>
      {#if process.type === 'agent'}
        {#if !chat}
          <span class="dock-detail interrupted">chat not attached</span>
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
        <span class="dock-detail">exited{process.exitCode !== undefined ? ` (${process.exitCode})` : ''}</span>
      {:else if status}
        <span class="dock-detail status" title={status}>{status}</span>
      {:else if process.source?.cwd}
        <span class="dock-detail">{process.source.cwd}</span>
      {/if}
    </span>

    <!--
      Restore is its own control, never the card's single action. A click focuses the
      process where it already is; only restore gives it room back in the desktop. Merging
      them would mean you could not look at a docked process without undocking it.
    -->
    <button
      type="button"
      class="dock-restore"
      class:suspended
      title={suspended ? 'Resume (fg) and restore to desktop' : 'Restore to desktop'}
      aria-label={suspended ? `Resume ${displayName}` : `Restore ${displayName} to desktop`}
      onclick={(e) => {
        e.stopPropagation();
        onRestore();
      }}
    >&#8599;</button>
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
  {/if}

  {#if showPreview && progressState && progressState !== 'clear'}
    <div
      class="dock-progress"
      class:error={progressState === 'error'}
      class:indeterminate={progressState === 'indeterminate' || progress === undefined}
      role="progressbar"
      aria-label={`${displayName} progress`}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={progress}
    >
      <span class="dock-progress-fill" style:width={progress !== undefined ? `${progress}%` : undefined}></span>
    </div>
  {/if}

  {#if showPreview && chatLines.length > 0}
    <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{chatLines.join('\n')}</pre>
  {:else if showPreview && process.type !== 'agent' && preview && preview.lines.some((l) => l.trim() !== '')}
    {#if miniature}
      <!--
        A miniature of the full panel: the SAME cols x rows, scaled down. The box takes the
        terminal's aspect ratio and the font is sized from the box's own width, so nothing
        reflows or crops differently from the real terminal — only smaller.
      -->
      <div
        class="dock-mini"
        aria-hidden="true"
        data-testid="dock-mini"
        style:aspect-ratio={`${miniature.cols * MINI_CHAR_W} / ${miniature.rows * MINI_LINE_H}`}
        style:width={`min(100%, ${MINI_MAX_HEIGHT_PX * miniature.ratio}px)`}
        style:background-color={miniature.bg}
      >
        <pre
          class="dock-preview dock-preview-mini"
          data-testid="dock-preview"
          style:font-size={`calc(100cqw / ${miniature.cols * MINI_CHAR_W})`}
          style:color={miniature.fg}
        >{#if miniature.runs}{#each miniature.runs as row, i}{#each row as run}<span style={runStyle(run, miniature.defaults)}>{run.t}</span>{/each}{#if i < miniature.runs.length - 1}{'\n'}{/if}{/each}{:else}{miniature.lines.join('\n')}{/if}</pre>
      </div>
    {:else}
      <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{preview.lines.join('\n')}</pre>
    {/if}
  {/if}

  <span class="sr-only" role="status">{displayName}: {ACTIVITY_STATE_LABEL[state]}</span>
</div>

<style>
  .dock-card {
    position: relative; /* StateRing anchors to this */
    display: flex;
    align-items: center;
    gap: var(--spacing-sm, 6px);
    padding: 6px 8px;
    border-radius: 4px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    cursor: pointer;
    user-select: none;
    overflow: hidden;
    flex-wrap: wrap; /* the mini terminal and progress bar take a full row below the header */
  }

  .dock-card:hover {
    background-color: var(--bg-hover, var(--bg-secondary));
  }

  .dock-card.foreground {
    border-color: var(--accent, #4a9eff);
  }

  .dock-card.exited {
    opacity: 0.65;
  }

  .dock-card.interrupted {
    border-left: 2px dashed var(--fg-muted, currentColor);
  }

  .dock-detail.waiting {
    opacity: 0.9;
    color: var(--accent-yellow, inherit);
  }

  .dock-detail.interrupted {
    opacity: 0.9;
    color: var(--accent-yellow, inherit);
  }

  .dock-detail.status {
    opacity: 0.85;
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

  /* The miniature's frame: sized by aspect-ratio, and a size container so the text can scale with it. */
  .dock-mini {
    flex: 0 0 auto;
    margin: 0 auto;
    container-type: inline-size;
    overflow: hidden;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
  }

  .dock-preview-mini {
    padding: 0;
    height: 100%;
    max-height: none;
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

  .dock-progress.indeterminate .dock-progress-fill {
    width: 35%;
    animation: dock-progress-slide 1.2s ease-in-out infinite;
  }

  @keyframes dock-progress-slide {
    0% { transform: translateX(-100%); }
    100% { transform: translateX(300%); }
  }

  @media (prefers-reduced-motion: reduce) {
    .dock-progress.indeterminate .dock-progress-fill {
      animation: none;
      width: 100%;
      opacity: 0.4;
    }
  }

  .dock-card.collapsed {
    justify-content: center;
    padding: 6px 0;
  }

  .dock-source {
    flex-shrink: 0;
    width: 16px;
    text-align: center;
    font-size: 10px;
    opacity: 0.75;
  }

  .dock-body {
    display: flex;
    flex-direction: column;
    min-width: 0; /* lets the children actually ellipsize */
    flex: 1;
  }

  .dock-name {
    font-size: 12px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-detail {
    font-size: 10px;
    opacity: 0.6;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-restore {
    flex-shrink: 0;
    background: none;
    border: none;
    color: inherit;
    cursor: pointer;
    opacity: 0;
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

  .dock-card:hover .dock-restore,
  .dock-restore:focus-visible,
  .dock-restore.suspended {
    opacity: 0.8;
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
