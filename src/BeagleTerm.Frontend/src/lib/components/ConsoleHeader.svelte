<script lang="ts">
  /**
   * The console's header (docs/features/cli.md, Decision 5): one 28 px row, `›_ Console · buildhost2 · buildhost3 · 4 live ·
   * 1 needs you · ⋯`. Up to three machine labels, the target first; then the live count — the same button as the
   * strip's, which opens the full live list. The list groups what
   * runs by where it is (here, docked, moved), so the ⋯ repeats none of it. The ⋯ holds the filter, the last move's undo, Stop all, and (once) the
   * older-daemon notice.
   */
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { portal } from '$lib/actions/portal';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import type { ConsoleMachine } from '$lib/utils/console-target';

  interface Props {
    machines: ConsoleMachine[];
    target: ConsoleMachine | undefined;
    live: number;
    needsYou: number;
    liveOnly: boolean;
    finishedHidden: number;
    olderDaemon: boolean;
    onToggleFilter: () => void;
    onOpenLiveList: () => void;
    onStopAll: () => void;
  }

  let {
    machines, target, live, needsYou, liveOnly, finishedHidden, olderDaemon,
    onToggleFilter, onOpenLiveList, onStopAll
  }: Props = $props();

  const shown = $derived(() => {
    const ordered = target ? [target, ...machines.filter((m) => m.hostKey !== target.hostKey)] : machines;
    return { labels: ordered.slice(0, 3).map((m) => m.label), more: Math.max(0, ordered.length - 3) };
  });

  /** The count is what the daemon last said: without a link to it, it is old news and reads as such. */
  const linkDown = $derived(connectionStore.bridgeStatus !== 'connected');

  let moreBtn = $state<HTMLButtonElement | undefined>(undefined);
  let menu = $state<{ x: number; y: number } | null>(null);

  const items = $derived.by((): ContextMenuItem[] => {
    const out: ContextMenuItem[] = [];
    if (olderDaemon) {
      out.push({ label: "This machine's BeagleTerm is older: commands to other machines open as tabs.", testId: 'console-older-daemon', action: () => {} });
    }
    if (consoleMoves.undoOffer) out.push({ label: 'Undo last move', testId: 'console-undo-move', action: () => consoleMoves.undoLast() });
    out.push({ label: liveOnly ? 'Show all rows' : 'Show live rows only', testId: 'console-filter', action: onToggleFilter });
    if (live > 0) out.push({ label: 'Stop all…', testId: 'console-stop-all', action: onStopAll });
    return out;
  });

  function openMenu(): void {
    if (!moreBtn) return;
    const r = moreBtn.getBoundingClientRect();
    menu = { x: r.left, y: r.bottom + 2 };
  }
</script>

<div class="console-header" class:stale={linkDown} data-testid="console-header">
  <!-- The shell's own header (its title template, #450) names the console; this row carries its machines, counts and ⋯. -->
  {#each shown().labels as label, i (label)}{#if i > 0}<span class="sep">·</span>{/if}<span class="machine" title={label}>{label}</span>{/each}
  {#if shown().more > 0}<span class="sep">·</span><span class="machine">+{shown().more} machines</span>{/if}
  {#if live > 0 || needsYou > 0}
    <span class="sep">·</span>
    <button type="button" class="count" data-testid="console-header-count" title={linkDown ? 'What was running when BeagleTerm lost its link. It is reconnecting.'
        : 'Everything this console started that is running: here, docked, moved'}
      onclick={onOpenLiveList}>
      {live} live{needsYou > 0 ? ` · ${needsYou} needs you` : ''}{linkDown ? ', last known' : ''}
    </button>
  {/if}
  {#if liveOnly}
    <span class="sep">·</span>
    <span class="filtered">Live · {finishedHidden} finished hidden · <button type="button" onclick={onToggleFilter}>Show all</button></span>
  {/if}
  <span class="spacer"></span>
  <button type="button" class="more" bind:this={moreBtn} aria-haspopup="menu" aria-label="Console actions" data-testid="console-more"
    onclick={() => (menu ? (menu = null) : openMenu())}>⋯</button>
</div>
{#if menu}
  <div use:portal>
    <ContextMenu {items} x={menu.x} y={menu.y} label="Console" onClose={() => (menu = null)} />
  </div>
{/if}

<style>
  .console-header {
    display: flex;
    align-items: center;
    gap: 6px;
    height: 28px;
    padding: 0 var(--spacing-md, 12px);
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    border-bottom: 1px solid var(--border-color, #3c4043);
    flex-shrink: 0;
  }
  .console-header.stale .machine,
  .console-header.stale .count {
    opacity: 0.6;
  }
  .machine {
    max-width: 80px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .sep {
    color: var(--fg-faint, #6f7378);
  }
  .spacer {
    flex: 1;
  }
  button {
    background: transparent;
    border: 0;
    color: inherit;
    cursor: pointer;
    font: inherit;
    padding: 0 2px;
  }
</style>
