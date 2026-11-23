<script lang="ts" module>
  import type { SessionManagerState } from '$lib/types/session-models';

  /** Where a desktop runs, as its host tag shows it. Absent for a local desktop. */
  export interface DesktopRowHost {
    /** Never empty: the host name, else the connection kind. */
    label: string;
    title: string;
    state?: SessionManagerState;
    color?: string;
  }
</script>

<script lang="ts">
  /**
   * One desktop in the rail (spec v11 §4.1, §7.4): a monogram tile with its corner badge, the
   * name, and a meta line of host tag · branch · path. Replaces `DesktopCard.svelte` and keeps
   * every contract the E2E suite reads from it (§9.1): the root is `card tab` with `active` /
   * `needs-input` / `collapsed`; `.tab-name` (absent when collapsed); `.tab-rename-input`;
   * `.tab-close`; `.card-initials`; `.state-indicator`; `.connection-badge`; `.unread-badge`.
   *
   * Phase 1b: no child rows, so no chevron yet — it arrives with the rows it would toggle (1c-ii).
   * The list is still a `tablist` and this row a `tab`; tree roles come with children (§5.3).
   */
  import { tick } from 'svelte';
  import type { Desktop } from '$lib/types/desktop';
  import {
    DESKTOP_BADGE_LABEL,
    desktopBadge,
    desktopStateIndicator
  } from '$lib/utils/desktop-aggregate';
  import { monogram } from '$lib/utils/monogram';
  import Monogram from './Monogram.svelte';
  import HostTag from './HostTag.svelte';
  import MetaLine, { type MetaPhrase } from './MetaLine.svelte';
  import RailIcon from './rail-icons.svelte';

  interface Props {
    desktop: Desktop;
    isActive: boolean;
    canClose: boolean;
    collapsed: boolean;
    /** `desktopStore.isDesktopExecuting` — the one definition of a desktop executing (§2.4). */
    executing: boolean;
    hasError?: boolean;
    /** Something on the desktop is blocked on the user. Distinct from executing and from failed. */
    needsInput?: boolean;
    /** Something finished or sent a notice while the user was away. */
    hasNews?: boolean;
    unreadCount?: number;
    /** The worst connection state across the desktop's remote session managers, if any. */
    connectionIndicator?: SessionManagerState;
    host?: DesktopRowHost;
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
    connectionIndicator,
    host,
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
  let renameInput = $state<HTMLInputElement | undefined>();

  const processCount = $derived(desktop.processes.length);
  const initials = $derived(monogram(desktop.name));
  const indicator = $derived(desktopStateIndicator(processCount, executing, hasError));
  // The open desktop has nothing unseen: looking at it is what clears news (attentionStore).
  const unseen = $derived(!isActive && (hasNews || unreadCount > 0));
  const badge = $derived(
    desktopBadge({ needsInput, connection: connectionIndicator, executing, failed: hasError, unseen })
  );
  const unreadText = $derived(unseen && unreadCount > 0 ? `${unreadCount > 99 ? '99+' : unreadCount} unread` : '');
  const badgeLabel = $derived(
    badge === null ? undefined : badge === 'unseen' && unreadText ? unreadText : DESKTOP_BADGE_LABEL[badge]
  );

  const phrases = $derived.by<MetaPhrase[]>(() => {
    const out: MetaPhrase[] = [];
    if (gitBranch) out.push({ key: 'branch', text: gitBranch, title: gitBranch, elide: true });
    if (cwd) out.push({ key: 'path', text: cwd, title: cwd, elide: true });
    return out;
  });

  /** What Enter does, and what the row would show a sighted user (§5.3). */
  const accessibleName = $derived(
    [
      desktop.name,
      host ? `on ${host.label}` : null,
      badgeLabel ?? null,
      canClose ? 'press Delete to close' : null
    ].filter(Boolean).join(', ')
  );

  async function startRename() {
    renaming = true;
    renameValue = desktop.name;
    await tick();
    renameInput?.focus();
    renameInput?.select();
  }

  function commitRename() {
    if (!renaming) return;
    const trimmed = renameValue.trim();
    if (trimmed) onRename(trimmed);
    renaming = false;
  }

  function handleRenameKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter') {
      e.preventDefault();
      commitRename();
    } else if (e.key === 'Escape') {
      e.preventDefault();
      renaming = false;
    }
  }

  $effect(() => {
    if (renameRequested) {
      void startRename();
      onRenameHandled?.();
    }
  });

  function openMenuFrom(e: MouseEvent) {
    e.stopPropagation();
    e.preventDefault();
    onContextMenu?.(e);
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="card tab"
  class:active={isActive}
  class:needs-input={needsInput}
  class:has-news={hasNews && !needsInput}
  class:collapsed
  class:dragging
  class:drop-above={dropPosition === 'above'}
  class:drop-below={dropPosition === 'below'}
  role="tab"
  tabindex="0"
  aria-selected={isActive}
  aria-live={needsInput || hasNews ? 'polite' : undefined}
  aria-label={accessibleName}
  draggable={!renaming}
  style:border-left-color={isActive && profileColor ? profileColor : undefined}
  title={collapsed ? desktop.name : 'Double-click to rename'}
  onclick={onActivate}
  ondblclick={() => void startRename()}
  oncontextmenu={(e) => onContextMenu?.(e)}
  onkeydown={(e) => {
    if (renaming) return;
    if (e.key === 'Enter' || e.key === ' ') { onActivate(); return; }
    // The keyboard equivalent of the mouse-only close affordance below.
    if (canClose && (e.key === 'Delete' || e.key === 'Backspace')) {
      e.preventDefault();
      onClose();
    }
  }}
  ondragstart={(e) => onDragStart?.(e)}
  ondragover={(e) => onDragOver?.(e)}
  ondragleave={(e) => onDragLeave?.(e)}
  ondrop={(e) => onDrop?.(e)}
  ondragend={(e) => onDragEnd?.(e)}
>
  <Monogram
    text={initials}
    tint={profileColor}
    active={isActive}
    {badge}
    {indicator}
    {badgeLabel}
  />

  {#if !collapsed}
    <span class="tx">
      <span class="l1">
        {#if renaming}
          <input
            bind:this={renameInput}
            class="card-rename-input tab-rename-input"
            type="text"
            bind:value={renameValue}
            onblur={commitRename}
            onkeydown={handleRenameKeydown}
            onclick={(e) => e.stopPropagation()}
            ondblclick={(e) => e.stopPropagation()}
            spellcheck="false"
            aria-label="Desktop name"
          />
        {:else}
          <span class="t tab-name">{desktop.name}</span>
        {/if}
      </span>
      <MetaLine {phrases} lead={host ? hostLead : undefined} />
    </span>

    <!--
      Row buttons follow the pattern the card always had: a <span aria-hidden> with onmousedown and
      NO tabindex. A focusable descendant of role="tab" is an axe nested-interactive finding, and axe
      counts tabindex="-1" as focusable. Keyboard users have Delete on the row and the context menu.
      Hidden with opacity, not display, so a forced click (resetAppState) still has a box to hit.
    -->
    <span class="acts">
      {#if onContextMenu}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span class="ib row-more" aria-hidden="true" title="More" onmousedown={openMenuFrom} onclick={(e) => e.stopPropagation()}>
          <RailIcon name="more" />
        </span>
      {/if}
      {#if canClose}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <span
          class="ib card-close tab-close"
          aria-hidden="true"
          title="Close desktop"
          onmousedown={(e) => { e.stopPropagation(); e.preventDefault(); onClose(); }}
          onclick={(e) => e.stopPropagation()}
        >
          <RailIcon name="x" />
        </span>
      {/if}
    </span>
  {/if}
</div>

{#snippet hostLead()}
  {#if host}
    <HostTag label={host.label} title={host.title} state={host.state} color={host.color} />
  {/if}
{/snippet}

<style>
  .card {
    position: relative;
    display: flex;
    align-items: center;
    gap: 8px;
    min-height: 40px;
    margin: 1px 6px;
    padding: 6px;
    border-radius: 4px;
    border-left: 0 solid transparent;
    cursor: pointer;
    font-family: var(--font-ui);
    font-size: var(--fs-title);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  .card:hover {
    background: var(--rail-hover);
  }

  .card:hover :global(.m) {
    color: var(--text-muted);
  }

  .card:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  /* Selection: the pane's own surface and an accent bar. Attention is the badge, focus the
     outline — three facts, three marks, none blended (§7.1). */
  .card.active {
    background: var(--surface-base);
    box-shadow: inset 3px 0 0 var(--accent), 0 0 0 1px var(--border);
    --bdg-bg: var(--surface-base);
  }

  .card.dragging {
    opacity: 0.4;
  }

  .card.drop-above::after,
  .card.drop-below::after {
    content: '';
    position: absolute;
    left: 0;
    right: 0;
    height: 2px;
    background: var(--accent);
    pointer-events: none;
  }

  .card.drop-above::after { top: -2px; }
  .card.drop-below::after { bottom: -2px; }

  .card.collapsed {
    justify-content: center;
    min-height: 36px;
    padding: 2px 0;
  }

  /* The 48px rail: the tile is the row (§7.7). */
  .card.collapsed :global(.card-initials) {
    width: 32px;
    height: 32px;
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    min-width: 0;
  }

  .t {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
    font-weight: 600;
  }

  .card.active .t {
    font-weight: 700;
  }

  .card-rename-input {
    flex: 1;
    min-width: 0;
    padding: 0 4px;
    border: 1px solid var(--focus-ring);
    border-radius: 2px;
    background: var(--surface-base);
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
    outline: none;
  }

  .acts {
    display: flex;
    gap: 2px;
    flex: none;
    align-self: center;
    opacity: 0;
    transition: opacity 0.1s;
  }

  .card:hover .acts,
  .card:focus-within .acts {
    opacity: 1;
  }

  .ib {
    width: 22px;
    height: 22px;
    border-radius: 4px;
    display: grid;
    place-items: center;
    color: var(--text-muted);
  }

  .ib:hover {
    background: var(--surface-hover);
    color: var(--text-primary);
  }

  @media (prefers-reduced-motion: reduce) {
    .acts { transition: none; }
  }
</style>
