<script lang="ts">
  /**
   * A pane's corner: the status that has no other home, floating over the output area's corner, never a row between
   * the output and the command bar (utils/pane-corner.ts says what it carries and why). It is a zero-height sticky
   * anchor in the scroller, so it takes no layout: the output's last line sits directly on the bar. The busy tab's
   * queue controls are not here: they sit at the command bar's end, where they never cover a block's own Stop.
   *
   * Away from the newest output (top corner with the entry at the bottom, bottom corner with it at the top), faded
   * while the output under it scrolls, reachable by keyboard (`Ctrl+Alt+L` lands here when nothing needs you; `←`/`→`
   * move, `Esc` leaves). What needs you is in the console's header (ConsoleHeader): floating here it lay over the first
   * blocks' own buttons for as long as it stood.
   */
  import { tick, untrack } from 'svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import { consoleLiveItems, liveLabelOf, type ConsoleLive } from '$lib/stores/console-live-items';
  import { cleanLine } from '$lib/utils/live-shelf';
  import { distinctNames } from '$lib/utils/live-strip';
  import LiveList from './LiveList.svelte';
  import { cornerEdge, cornerFaded, cornerVisible, CORNER_FADE_MS } from '$lib/utils/pane-corner';

  interface Props {
    cli?: ConsoleLive | null;
    entryAtTop?: boolean;
    /** The scroller's visible height: with the entry at the top the corner sits at its bottom edge. */
    viewHeight?: number;
    /** The scroller under the corner: while it scrolls, the corner fades. */
    scroller?: () => HTMLElement | undefined;
    /** Where the keyboard goes on Esc. */
    onLeave?: () => void;
  }

  let { cli = null, entryAtTop = false, viewHeight = 0, scroller, onLeave }: Props = $props();

  let listOpen = $state(false);
  let hovered = $state(false);
  let focused = $state(false);
  let scrolling = $state(false);
  let cornerEl = $state<HTMLDivElement | undefined>(undefined);
  let list = $state<{ focusFirst: () => void } | undefined>(undefined);

  const now = $derived(activityClock.now);
  const live = $derived(consoleLiveItems(cli, now));
  const items = $derived(live.items);
  const names = $derived(distinctNames(items));
  const undo = $derived(cli ? consoleMoves.undoOffer : null);
  const waiting = $derived(cli?.waiting ?? []);
  const visible = $derived(cornerVisible({ undo: !!undo, waiting: waiting.length, listOpen: listOpen && items.length > 0 }));
  const faded = $derived(cornerFaded({ scrolling, hovered, focused, asks: waiting.some((w) => w.question) }));
  const multiMachine = $derived(new Set(items.map((i) => i.machineNumber)).size > 1);
  const edge = $derived(cornerEdge(entryAtTop));

  $effect(() => {
    if (items.length === 0) return;
    return untrack(() => activityClock.acquire());
  });

  // Fade while the output under the corner scrolls.
  $effect(() => {
    const el = scroller?.();
    if (!el || !visible) return;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const onScroll = () => {
      scrolling = true;
      if (timer) clearTimeout(timer);
      timer = setTimeout(() => { timer = null; scrolling = false; }, CORNER_FADE_MS);
    };
    el.addEventListener('scroll', onScroll, { passive: true });
    return () => {
      el.removeEventListener('scroll', onScroll);
      if (timer) clearTimeout(timer);
      scrolling = false;
    };
  });

  function go(key: string): void {
    const t = live.targets.get(key);
    if (t) cli?.onGoTo(t);
  }

  function focusables(): HTMLElement[] {
    return [...(cornerEl?.querySelectorAll<HTMLElement>('button:not(:disabled)') ?? [])];
  }

  function onKey(e: KeyboardEvent): void {
    if (e.key === 'Escape') {
      e.preventDefault();
      listOpen = false;
      onLeave?.();
      return;
    }
    if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
    const all = focusables();
    const at = all.indexOf(document.activeElement as HTMLElement);
    e.preventDefault();
    all[(at + (e.key === 'ArrowRight' ? 1 : -1) + all.length) % all.length]?.focus();
  }

  /** The console header's count: the full live list, which takes the keyboard. */
  export function openLiveList(): void {
    listOpen = !listOpen;
    if (listOpen) void tick().then(() => list?.focusFirst());
  }

  /** The leader menu's way to the list: opens it (never closes it) and takes the keyboard. False when nothing runs. */
  export function focusLiveList(): boolean {
    if (items.length === 0) return false;
    listOpen = true;
    void tick().then(() => list?.focusFirst());
    return true;
  }

  /** `Ctrl+Alt+L`, when nothing needs you: the corner's first control takes the keyboard; with no control showing (a
   *  command waiting for its machine is only text), the live list opens. False when there is nothing to focus. */
  export function focusCorner(): boolean {
    if (focusables().length === 0) {
      if (items.length === 0) return false;
      listOpen = true;
    }
    void tick().then(() => focusables()[0]?.focus());
    return true;
  }
</script>

<!-- Always mounted, empty when there is nothing to show: the scroller's stick-to-bottom watches its direct children
     (stick-to-bottom.ts), so an anchor coming and going read as new output and pinned the view back to the end. -->
<div class="corner-anchor" class:bottom={edge === 'bottom'} style:--corner-view-h="{viewHeight}px">
  {#if visible}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div
      bind:this={cornerEl}
      class="pane-corner"
      class:faded
      role="region"
      aria-label="This pane's status"
      data-testid="pane-corner"
      onkeydown={onKey}
      onpointerenter={() => (hovered = true)}
      onpointerleave={() => (hovered = false)}
      onfocusin={() => (focused = true)}
      onfocusout={(e) => { if (!cornerEl?.contains(e.relatedTarget as Node | null)) focused = false; }}
    >
      {#if undo}
        <div class="undo" data-testid="corner-undo">
          <span title={undo.stub.name}>Moved {liveLabelOf(undo.stub.daemonProcessId, undo.stub.name).title} to {undo.stub.place.kind === 'desktop' ? undo.stub.place.desktopName ?? 'another desktop' : undo.stub.place.kind}</span>
          <button type="button" onclick={() => consoleMoves.undoLast()}>Undo (Ctrl+Alt+Z)</button>
          <button type="button" aria-label="Dismiss" onclick={() => consoleMoves.dismissOffer()}>✕</button>
        </div>
      {/if}
      {#each waiting as w (w.command + w.since)}
        <!-- Accepted, and not started: its machine is still connecting, or it asks before it runs. -->
        <div class="waiting-row" class:asks={!!w.question} data-testid="waiting-row">
          <span title={w.command}>◌ {cleanLine(w.command, 40)} · {w.question ?? `waiting for ${w.machine}`}</span>
          {#each w.actions ?? [] as a (a.label)}<button type="button" onclick={a.run}>{a.label}</button>{/each}
        </div>
      {/each}
      {#if listOpen && items.length > 0}
        <LiveList bind:this={list} {items} {names} {multiMachine}
          onGo={(key) => { listOpen = false; void tick().then(() => go(key)); }} onClose={() => { listOpen = false; onLeave?.(); }} />
      {/if}
    </div>
  {/if}
</div>

<style>
  /* Zero height and sticky: pinned to the scroller's edge, taking no room in the list. */
  .corner-anchor {
    position: sticky;
    top: 0;
    height: 0;
    /* Above a running terminal's sticky header (ExecutionBlock, 7), below dialogs and menus. */
    z-index: 8;
  }
  .pane-corner {
    position: absolute;
    top: 6px;
    right: 0;
    display: flex;
    flex-direction: column;
    align-items: flex-end;
    gap: 4px;
    max-width: min(100%, 560px);
    padding: 4px 6px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: color-mix(in srgb, var(--bg-tertiary) 94%, transparent);
    box-shadow: 0 2px 8px rgb(0 0 0 / 25%);
    color: var(--fg-secondary);
    font-size: 12px;
    transition: opacity 0.2s ease;
  }
  /* The bottom corner: the anchor stays at the scroller's top edge, and the box is placed against its bottom one. */
  .corner-anchor.bottom .pane-corner {
    top: calc(var(--corner-view-h) - 6px);
    transform: translateY(-100%);
  }
  .pane-corner.faded {
    opacity: 0.25;
  }
  .waiting-row,
  .undo {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 6px;
  }
  button {
    padding: 2px 8px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font: inherit;
    cursor: pointer;
  }
  button:hover:not(:disabled) {
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }
  button:focus-visible {
    outline: 1px solid var(--border-focus);
    outline-offset: 1px;
  }
  .waiting-row.asks { color: var(--tx-needs); }
  @media (pointer: coarse) {
    button { min-height: 36px; }
  }
</style>
