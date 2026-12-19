<script lang="ts">
  /**
   * The console's header (docs/features/cli.md, Decision 5): one 28 px row, `›_ Console · build2 · build3 · 4 live ·
   * 1 needs you · ⋯`. Up to three machine labels, the target first; then the live count — the same button as the
   * strip's, which opens the full live list. Its ⋯ holds the filter, the Moved list, Stop all, and (once) the
   * older-daemon notice.
   */
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { portal } from '$lib/actions/portal';
  import { consoleMoves, type MoveStub } from '$lib/stores/console-moves.svelte';
  import type { ConsoleMachine } from '$lib/utils/console-target';

  interface Props {
    machines: ConsoleMachine[];
    target: ConsoleMachine | undefined;
    live: number;
    needsYou: number;
    liveOnly: boolean;
    finishedHidden: number;
    stubs: MoveStub[];
    olderDaemon: boolean;
    onToggleFilter: () => void;
    onOpenLiveList: () => void;
    onShow: (stub: MoveStub) => void;
    onBringBack: (stub: MoveStub) => void;
    onStopAll: () => void;
  }

  let {
    machines, target, live, needsYou, liveOnly, finishedHidden, stubs, olderDaemon,
    onToggleFilter, onOpenLiveList, onShow, onBringBack, onStopAll
  }: Props = $props();

  const shown = $derived(() => {
    const ordered = target ? [target, ...machines.filter((m) => m.hostKey !== target.hostKey)] : machines;
    return { labels: ordered.slice(0, 3).map((m) => m.label), more: Math.max(0, ordered.length - 3) };
  });

  let moreBtn = $state<HTMLButtonElement | undefined>(undefined);
  let menu = $state<{ x: number; y: number } | null>(null);

  const items = $derived.by((): ContextMenuItem[] => {
    const out: ContextMenuItem[] = [];
    if (olderDaemon) {
      out.push({ label: "This machine's BeagleTerm is older: commands to other machines open as tabs.", testId: 'console-older-daemon', action: () => {} });
    }
    if (consoleMoves.undoOffer) out.push({ label: 'Undo last move', testId: 'console-undo-move', action: () => consoleMoves.undoLast() });
    out.push({ label: liveOnly ? 'Show all rows' : 'Show live rows only', testId: 'console-filter', action: onToggleFilter });
    const moved = stubs.filter((s) => !s.endedAt);
    const ended = stubs.filter((s) => s.endedAt).slice(-20);
    for (const s of [...moved, ...ended]) {
      out.push({
        label: `Moved: ${s.name} · ${s.endedAt ? 'ended' : s.place.kind === 'desktop' ? s.place.desktopName ?? 'another desktop' : s.place.kind}`,
        testId: 'console-moved',
        action: () => onShow(s)
      });
      if (!s.endedAt) out.push({ label: `Bring back ${s.name}`, testId: 'console-bring-back', action: () => onBringBack(s) });
    }
    if (live > 0) out.push({ label: 'Stop all…', testId: 'console-stop-all', action: onStopAll });
    return out;
  });

  function openMenu(): void {
    if (!moreBtn) return;
    const r = moreBtn.getBoundingClientRect();
    menu = { x: r.left, y: r.bottom + 2 };
  }
</script>

<div class="console-header" data-testid="console-header">
  <!-- The shell's own header (its title template, #450) names the console; this row carries its machines, counts and ⋯. -->
  {#each shown().labels as label, i (label)}{#if i > 0}<span class="sep">·</span>{/if}<span class="machine" title={label}>{label}</span>{/each}
  {#if shown().more > 0}<span class="sep">·</span><span class="machine">+{shown().more} machines</span>{/if}
  {#if live > 0 || needsYou > 0}
    <span class="sep">·</span>
    <button type="button" class="count" data-testid="console-header-count" onclick={onOpenLiveList}>
      {live} live{needsYou > 0 ? ` · ${needsYou} needs you` : ''}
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
  .glyph {
    font-family: var(--font-mono, monospace);
  }
  .title {
    color: var(--fg-secondary, #c4c7c5);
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
