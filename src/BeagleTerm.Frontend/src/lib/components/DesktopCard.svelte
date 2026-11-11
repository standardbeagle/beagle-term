<script lang="ts">
  import { tick } from 'svelte';
  import type { Desktop } from '$lib/types/desktop';
  import type { ConnectionKind, SessionManagerState } from '$lib/types/session-models';
  import type { ActivityState } from '$lib/utils/activity-state';
  import StateRing from './StateRing.svelte';

  interface Props {
    desktop: Desktop;
    isActive: boolean;
    canClose: boolean;
    collapsed: boolean;
    executing: boolean;
    hasError?: boolean;
    /**
     * An agent on this desktop is blocked waiting for the user. Distinct from `executing`
     * (work in flight, nothing wanted from you) and from `hasError` (already went wrong):
     * this is work that has STOPPED and will not resume until you look.
     */
    needsInput?: boolean;
    /** Something here finished or sent a notice while you were away. Told, not asked: no pulse. */
    hasNews?: boolean;
    unreadCount?: number;
    sourceKind?: ConnectionKind;
    connectionIndicator?: SessionManagerState;
    connectionBadge?: string;
    profileColor?: string;
    gitBranch?: string;
    cwd?: string;
    renameRequested?: boolean;
    onActivate: () => void;
    onClose: () => void;
    onRename: (newName: string) => void;
    onRenameHandled?: () => void;
    onContextMenu?: (e: MouseEvent) => void;
    onDragStart?: (e: DragEvent) => void;
    onDragOver?: (e: DragEvent) => void;
    onDragLeave?: (e: DragEvent) => void;
    onDrop?: (e: DragEvent) => void;
    onDragEnd?: (e: DragEvent) => void;
    dragging?: boolean;
    dropPosition?: 'above' | 'below' | null;
  }

  let {
    desktop,
    isActive,
    canClose,
    collapsed,
    executing,
    hasError = false,
    needsInput = false,
    hasNews = false,
    unreadCount = 0,
    sourceKind = 'local',
    connectionIndicator,
    connectionBadge,
    profileColor,
    gitBranch,
    cwd,
    renameRequested = false,
    onActivate,
    onClose,
    onRename,
    onRenameHandled,
    onContextMenu,
    onDragStart,
    onDragOver,
    onDragLeave,
    onDrop,
    onDragEnd,
    dragging = false,
    dropPosition = null
  }: Props = $props();

  let renaming = $state(false);
  let renameValue = $state('');

  let processCount = $derived(desktop.processes.length);
  let processLabel = $derived(
    processCount === 1 ? '1 process' : `${processCount} processes`
  );

  // `cwd` arrives ready to render (DesktopSidebar collapses it against the session's own home).
  // This used to guess the home directory here with a regex matching /home/x, C:\Users\x and
  // /Users/x — wrong for every account living somewhere else (/root, a service account, a
  // redirected profile), and a second implementation of a rule the prompt already had.
  let abbreviatedCwd = $derived(() => cwd ?? '');

  let initials = $derived(() => {
    const parts = desktop.name.trim().split(/\s+/);
    if (parts.length >= 2) return (parts[0][0] + parts[1][0]).toUpperCase();
    return desktop.name.slice(0, 2).toUpperCase();
  });

  function startRename() {
    renaming = true;
    renameValue = desktop.name;
    tick().then(() => {
      const input = document.querySelector('.card-rename-input') as HTMLInputElement;
      input?.focus();
      input?.select();
    });
  }

  function commitRename() {
    if (!renaming) return;
    const trimmed = renameValue.trim();
    if (trimmed) onRename(trimmed);
    renaming = false;
  }

  function cancelRename() {
    renaming = false;
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      cancelRename();
    }
  }

  $effect(() => {
    if (renameRequested) {
      startRename();
      onRenameHandled?.();
    }
  });

  /**
   * The same ring a docked card wears, for the desktop as a whole. A desktop is an aggregate, so the
   * order differs from a single surface's on one point: a question anywhere on it outranks a dropped
   * connection, because answering it is the user's next act and the tab is how they get there.
   */
  const ringState = $derived<ActivityState>(
    needsInput
      ? 'needs-input'
      : connectionIndicator === 'disconnected' || connectionIndicator === 'failed'
        ? 'disconnected'
        : executing
          ? 'working'
          : 'ready'
  );
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="card tab"
  class:active={isActive}
  class:needs-input={needsInput}
  class:has-news={hasNews && !needsInput}
  class:collapsed={collapsed}
  class:dragging={dragging}
  class:drop-above={dropPosition === 'above'}
  class:drop-below={dropPosition === 'below'}
  role="tab"
  tabindex="0"
  aria-selected={isActive}
  aria-live={needsInput || hasNews ? 'polite' : undefined}
  draggable={!renaming}
  style:border-left-color={isActive && profileColor ? profileColor : undefined}
  onclick={onActivate}
  ondblclick={startRename}
  oncontextmenu={(e) => { if (onContextMenu) onContextMenu(e); }}
  onkeydown={(e) => {
    if (e.key === 'Enter' || e.key === ' ') { onActivate(); return; }
    // Keyboard equivalent of the mouse-only close affordance (see the
    // aria-hidden close button below).
    if (canClose && (e.key === 'Delete' || e.key === 'Backspace')) {
      e.preventDefault();
      onClose();
    }
  }}
  aria-label="{desktop.name}{canClose ? ' — press Delete to close' : ''}"
  ondragstart={(e) => { if (onDragStart) onDragStart(e); }}
  ondragover={(e) => { if (onDragOver) onDragOver(e); }}
  ondragleave={(e) => { if (onDragLeave) onDragLeave(e); }}
  ondrop={(e) => { if (onDrop) onDrop(e); }}
  ondragend={(e) => { if (onDragEnd) onDragEnd(e); }}
  title={collapsed ? desktop.name : 'Double-click to rename'}
>
  <!-- The card is a role="tab" with its own aria-live, so the ring does not announce again. -->
  <StateRing state={ringState} announce={false} />
  {#if collapsed}
    <span class="card-initials">
      {#if connectionIndicator}
        <span
          class="connection-dot"
          class:dot-connected={connectionIndicator === 'connected'}
          class:dot-reconnecting={connectionIndicator === 'reconnecting'}
          class:dot-disconnected={connectionIndicator === 'disconnected' || connectionIndicator === 'failed'}
        ></span>
      {:else}
        <span
          class="state-indicator"
          class:state-idle={processCount > 0 && !executing && !hasError}
          class:state-executing={executing}
          class:state-error={hasError && !executing}
          class:state-none={processCount === 0}
        ></span>
      {/if}
      {initials()}
      {#if unreadCount > 0}
        <span class="unread-badge">{unreadCount > 99 ? '99+' : unreadCount}</span>
      {/if}
    </span>
  {:else}
    <div class="card-header">
      {#if connectionIndicator}
        <span
          class="connection-dot"
          class:dot-connected={connectionIndicator === 'connected'}
          class:dot-reconnecting={connectionIndicator === 'reconnecting'}
          class:dot-disconnected={connectionIndicator === 'disconnected' || connectionIndicator === 'failed'}
        ></span>
      {/if}
      {#if renaming}
        <input
          class="card-rename-input tab-rename-input"
          type="text"
          bind:value={renameValue}
          onblur={commitRename}
          onkeydown={handleKeydown}
          onclick={(e) => e.stopPropagation()}
          spellcheck="false"
        />
      {:else}
        <span class="card-name tab-name">{desktop.name}</span>
      {/if}
      {#if canClose}
        <!--
          Deliberately a <span>, not a <button>: any focusable descendant of
          role="tab" is an axe-core serious finding (nested-interactive), and
          axe counts tabindex="-1" as focusable, so demoting a button is not
          enough. This is a hover-revealed, mouse-only affordance (onmousedown,
          never a click/keyboard handler), so it loses nothing by leaving the
          a11y tree — keyboard users close the desktop with Delete/Backspace on
          the tab itself, wired in the onkeydown above, which is strictly more
          than they could do before.
        -->
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span
          class="card-close tab-close"
          aria-hidden="true"
          onmousedown={(e) => { e.stopPropagation(); e.preventDefault(); onClose(); }}
          title="Close desktop"
        >&times;</span>
      {/if}
    </div>
    <div class="card-detail">
      {#if gitBranch}
        <span class="card-branch">{gitBranch}</span>
        {#if abbreviatedCwd()}
          <span class="card-separator">&middot;</span>
        {/if}
      {/if}
      {#if abbreviatedCwd()}
        <span class="card-cwd">{abbreviatedCwd()}</span>
      {/if}
    </div>
    <div class="card-detail">
      <span
        class="state-indicator"
        class:state-idle={processCount > 0 && !executing && !hasError}
        class:state-executing={executing}
        class:state-error={hasError && !executing}
        class:state-none={processCount === 0}
      ></span>
      <!-- One label for where the desktop runs: kind and host together, where they used to be a
           row of their own plus a second "ssh" tag beside the process count. -->
      {#if connectionBadge}
        <span class="source-icon connection-badge" title={connectionBadge}>{connectionBadge}</span>
      {:else if sourceKind === 'ssh'}
        <span class="source-icon" title="SSH">ssh</span>
      {:else if sourceKind === 'wsl'}
        <span class="source-icon" title="WSL">wsl</span>
      {:else if sourceKind === 'docker'}
        <span class="source-icon" title="Docker">docker</span>
      {/if}
      <span class="card-processes">{processLabel}</span>
      {#if unreadCount > 0}
        <span class="unread-badge">{unreadCount > 99 ? '99+' : unreadCount}</span>
      {/if}
    </div>
  {/if}
</div>

<style>
  .card {
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: var(--spacing-sm) var(--spacing-sm);
    border-left: 2px solid transparent;
    cursor: pointer;
    transition: background-color 0.1s, border-color 0.1s;
    overflow: hidden;
    position: relative; /* StateRing anchors to this */
  }

  .card:hover {
    background-color: var(--bg-hover, var(--bg-tertiary));
  }

  .card.dragging {
    opacity: 0.4;
  }

  /*
   * A desktop whose agent is blocked on the user. The ring (StateRing, the same one a docked card
   * wears) does the pulsing, and handles reduced motion itself; the card holds a lit orange edge and
   * tint so a collapsed sidebar (initials only) is as visible as an expanded one.
   *
   * It goes down when the user looks at the tab, not when they answer (see
   * attentionStore.clearDesktop) — an indicator that outlives the look is one you learn to ignore.
   */
  .card.needs-input {
    border-left-color: var(--accent-orange);
    background-color: color-mix(in srgb, var(--accent-orange) 12%, transparent);
  }

  /* Finished or a notice: lit but still. Pulsing is kept for work that has stopped on you. */
  .card.has-news {
    border-left-color: var(--accent-blue);
    background-color: color-mix(in srgb, var(--accent-blue) 10%, transparent);
  }

  .card.drop-above {
    box-shadow: 0 -2px 0 0 var(--accent-blue);
  }

  .card.drop-below {
    box-shadow: 0 2px 0 0 var(--accent-blue);
  }

  .card.active {
    background-color: var(--bg-tertiary);
    border-left-color: var(--accent-green);
  }

  .card.collapsed {
    align-items: center;
    justify-content: center;
    padding: var(--spacing-sm) var(--spacing-xs);
  }

  .card-header {
    display: flex;
    align-items: center;
    gap: 4px;
    min-width: 0;
  }

  .card-name {
    flex: 1;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.85);
    font-weight: 500;
  }

  .card-close {
    display: flex;
    align-items: center;
    justify-content: center;
    width: 16px;
    height: 16px;
    padding: 0;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-muted);
    font-size: 14px;
    line-height: 1;
    cursor: pointer;
    opacity: 0;
    flex-shrink: 0;
    transition: opacity 0.1s, background-color 0.1s;
  }

  .card:hover .card-close {
    opacity: 1;
  }

  .card-close:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .card-detail {
    display: flex;
    align-items: center;
    gap: 4px;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.75);
    color: var(--fg-muted);
    overflow: hidden;
  }

  .card-branch {
    color: var(--accent-green);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .card-separator {
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .card-cwd {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .card-processes {
    white-space: nowrap;
  }

  /* Kind and host on the status line: a host name is not uppercased, and it yields width to the
     process count rather than pushing it off the card. */
  .source-icon.connection-badge {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    text-transform: none;
    letter-spacing: 0;
    flex-shrink: 1;
    min-width: 0;
  }

  .state-indicator {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
    background-color: var(--fg-muted);
    opacity: 0.4;
  }

  .state-indicator.state-idle {
    background-color: var(--accent-green);
    opacity: 1;
  }

  .state-indicator.state-executing {
    background-color: var(--intent-info);
    opacity: 1;
    animation: pulse-state 1s ease-in-out infinite;
  }

  .state-indicator.state-error {
    background-color: var(--intent-error);
    opacity: 1;
  }

  .state-indicator.state-none {
    background-color: var(--fg-muted);
    opacity: 0.4;
  }

  @keyframes pulse-state {
    0%, 100% { opacity: 1; }
    50% { opacity: 0.3; }
  }

  .source-icon {
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.6);
    color: var(--intent-info);
    text-transform: uppercase;
    letter-spacing: 0.5px;
    flex-shrink: 0;
  }

  .unread-badge {
    background-color: var(--intent-info);
    color: var(--surface-base);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.6);
    font-weight: 700;
    line-height: 1;
    padding: 1px 4px;
    border-radius: 8px;
    flex-shrink: 0;
    min-width: 14px;
    text-align: center;
  }

  .card-rename-input {
    flex: 1;
    background: var(--bg-primary);
    border: 1px solid var(--accent-green);
    border-radius: 2px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.85);
    padding: 0 4px;
    min-width: 0;
    outline: none;
  }

  .card-initials {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 2px;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.75);
    font-weight: 600;
    letter-spacing: 0.5px;
  }

  .connection-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .dot-connected {
    background-color: var(--accent-green);
  }

  .dot-reconnecting {
    background-color: var(--intent-warning);
    animation: pulse-dot 1s ease-in-out infinite;
  }

  .dot-disconnected {
    background-color: var(--intent-error);
  }

  @keyframes pulse-dot {
    0%, 100% { opacity: 1; }
    50% { opacity: 0.3; }
  }
</style>
