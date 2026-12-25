<script lang="ts">
  /**
   * The console's header (docs/features/cli.md, Decision 5): one 28 px row, `›_ Console · buildhost2 · buildhost3 · 4 live ·
   * 1 needs you · ⋯`. Up to three machine labels, the target first; then the live count, a button that opens the full
   * live list; then a button for each item that needs you, which goes to it wherever it moved. The list groups what
   * runs by where it is (here, docked, moved), so the ⋯ repeats none of it. The ⋯ holds the filter, the last move's undo, Stop all, and (once) the
   * older-daemon notice.
   */
  import { tick } from 'svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { portal } from '$lib/actions/portal';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import { connectionStore } from '$lib/stores/connection.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { consoleLiveItems, type ConsoleLive } from '$lib/stores/console-live-items';
  import { countText, distinctNames, headerRoom, layoutStrip } from '$lib/utils/live-strip';
  import type { ConsoleMachine } from '$lib/utils/console-target';

  interface Props {
    machines: ConsoleMachine[];
    target: ConsoleMachine | undefined;
    cli: ConsoleLive;
    liveOnly: boolean;
    finishedHidden: number;
    olderDaemon: boolean;
    onToggleFilter: () => void;
    onOpenLiveList: () => void;
    onStopAll: () => void;
    /** Where the keyboard goes on Esc. */
    onLeave?: () => void;
  }

  let {
    machines, target, cli, liveOnly, finishedHidden, olderDaemon,
    onToggleFilter, onOpenLiveList, onStopAll, onLeave
  }: Props = $props();

  const shown = $derived(() => {
    const ordered = target ? [target, ...machines.filter((m) => m.hostKey !== target.hostKey)] : machines;
    return { labels: ordered.slice(0, 3).map((m) => m.label), more: Math.max(0, ordered.length - 3) };
  });

  /** The count is what the daemon last said: without a link to it, it is old news and reads as such. */
  const linkDown = $derived(connectionStore.bridgeStatus !== 'connected');

  let width = $state(0);
  const running = $derived(consoleLiveItems(cli, activityClock.now));
  const live = $derived(running.items.length);
  const names = $derived(distinctNames(running.items));
  // As many buttons as the row has room for; past that, the first and `+N`, which opens the list.
  const room = $derived(headerRoom(width));
  const needs = $derived(layoutStrip(running.items, room.needsYou));
  let headerEl = $state<HTMLDivElement | undefined>(undefined);

  /** `Ctrl+Alt+L`: the first item that needs you takes the keyboard. False when nothing does. */
  export function focusNeedsYou(): boolean {
    const first = headerEl?.querySelector<HTMLElement>('[data-chip]');
    first?.focus();
    return !!first;
  }

  const chips = () => [...(headerEl?.querySelectorAll<HTMLElement>('[data-chip]') ?? [])];

  // A width change swaps buttons for `+N` and back, and an answered question takes its button away: one that goes while
  // it has the keyboard hands it to the one now in its place, the last one to the entry.
  $effect.pre(() => {
    void needs;
    const had = document.activeElement as HTMLElement | null;
    const at = had ? chips().indexOf(had) : -1;
    if (at < 0) return;
    void tick().then(() => {
      if (had!.isConnected || (document.activeElement && document.activeElement !== document.body)) return;
      const now = chips();
      if (now.length > 0) now[Math.min(at, now.length - 1)].focus();
      else onLeave?.();
    });
  });

  function onChipKey(e: KeyboardEvent): void {
    if (e.key === 'Escape') {
      e.preventDefault();
      onLeave?.();
      return;
    }
    if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
    const all = chips();
    e.preventDefault();
    all[(all.indexOf(e.currentTarget as HTMLElement) + (e.key === 'ArrowRight' ? 1 : -1) + all.length) % all.length]?.focus();
  }

  function goTo(key: string): void {
    const target = running.targets.get(key);
    if (target) cli.onGoTo(target);
  }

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

<div class="console-header" class:tiny={room.tiny} class:stale={linkDown} data-testid="console-header" bind:this={headerEl} bind:clientWidth={width}>
  <!-- The shell's own header (its title template, #450) names the console; this row carries its machines, counts and ⋯. -->
  {#if !room.tiny || live === 0}
    {#each shown().labels as label, i (label)}{#if i > 0}<span class="sep">·</span>{/if}<span class="machine" title={label}>{label}</span>{/each}
    {#if shown().more > 0}<span class="sep">·</span><span class="machine">+{shown().more} machines</span>{/if}
    {#if live > 0}<span class="sep">·</span>{/if}
  {/if}
  {#if live > 0}
    <button type="button" class="count" data-testid="console-header-count" title={linkDown ? 'What was running when BeagleTerm lost its link. It is reconnecting.'
        : 'Everything this console started that is running: here, docked, moved'}
      onclick={onOpenLiveList}>
      <!-- In a narrow row the buttons beside it say who needs you: the count says only what runs. -->
      {countText({ live, needsYouCount: room.short ? 0 : needs.needsYouCount })}{linkDown && !room.short ? ', last known' : ''}
    </button>
    {#each needs.needsYou as item (item.key)}
      <button type="button" class="chip" data-chip data-testid="console-needs-you" title={`Go to ${item.name}`}
        onclick={() => goTo(item.key)} onkeydown={onChipKey}>
        <span class="orb" aria-hidden="true">!</span>
        <span class="name">{names.get(item.key) ?? item.name}</span>
        {#if item.project}<span class="place">{item.project}</span>{/if}
        {#if item.place}<span class="place">({item.place})</span>{/if}
        {#if needs.multiMachine}<span class="place">{item.machineLabel}</span>{/if}
      </button>
    {/each}
    {#if needs.needsYouMore > 0}
      <button type="button" class="chip more-needs" data-chip title="Show them all in the list of what runs"
        aria-label={`${needs.needsYouMore} more need you. Show them all in the list of what runs`} onclick={onOpenLiveList} onkeydown={onChipKey}>+{needs.needsYouMore}</button>
    {/if}
  {/if}
  {#if liveOnly}
    {#if !room.tiny}<span class="sep">·</span>{/if}
    <span class="filtered">{#if !room.short}Live · {finishedHidden} finished hidden ·{' '}{/if}<button type="button" aria-label="Show all"
      title={`Only live rows are shown: ${finishedHidden} finished hidden`} onclick={onToggleFilter}>{room.tiny ? 'All' : 'Show all'}</button></span>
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
  .console-header.tiny {
    gap: 4px;
    padding: 0 6px;
  }
  .machine {
    min-width: 0;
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
  .more {
    flex-shrink: 0;
  }
  button {
    background: transparent;
    border: 0;
    color: inherit;
    cursor: pointer;
    font: inherit;
    padding: 0 2px;
  }
  .count,
  .filtered {
    white-space: nowrap;
  }
  .chip {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    min-width: 48px;
    max-width: 260px;
    height: 24px;
    padding: 0 8px;
    border: 1px solid var(--state-needs);
    border-radius: 12px;
    color: var(--tx-needs);
    font-weight: 600;
    white-space: nowrap;
  }
  .chip:hover {
    background: var(--bg-hover);
  }
  .chip:focus-visible {
    outline: 1px solid var(--border-focus);
    outline-offset: 1px;
  }
  .chip.more-needs {
    min-width: 0;
    flex-shrink: 0;
  }
  .chip .name,
  .chip .place {
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .chip .place {
    flex-shrink: 3;
    color: var(--fg-muted);
    font-weight: 400;
  }
  .chip .orb {
    flex-shrink: 0;
    box-sizing: border-box;
    width: 1.35em;
    height: 1.35em;
    border: 1px solid currentColor;
    border-radius: 50%;
    font-size: 0.75em;
    line-height: 1.13;
    text-align: center;
  }
</style>
