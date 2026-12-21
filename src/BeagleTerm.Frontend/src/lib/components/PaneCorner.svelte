<script lang="ts">
  /**
   * A pane's corner: the status that has no other home, floating over the output area's corner, never a row between
   * the output and the command bar (utils/pane-corner.ts says what it carries and why). It is a zero-height sticky
   * anchor in the scroller, so it takes no layout: the output's last line sits directly on the bar.
   *
   * Away from the newest output (top corner with the entry at the bottom, bottom corner with it at the top), faded
   * while the output under it scrolls, reachable by keyboard (`Ctrl+Alt+L` lands here; `←`/`→` move, `Esc` leaves).
   */
  import { tick, untrack } from 'svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { consoleMoves, type MoveStub } from '$lib/stores/console-moves.svelte';
  import { executionShelfState, cleanLine } from '$lib/utils/live-shelf';
  import { distinctNames, layoutStrip, type StripItem } from '$lib/utils/live-strip';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { busyText, cornerEdge, cornerFaded, cornerVisible, CORNER_FADE_MS } from '$lib/utils/pane-corner';
  import { stopControlLabel, type StopControl } from '$lib/utils/execution-stop';
  import type { ConsoleMachine } from '$lib/utils/console-target';
  import type { Execution } from '$lib/types/terminal';

  interface Busy {
    queued: number;
    control: StopControl | null;
    onBackground: () => void;
    onStopQueue: () => void;
  }

  /** The console's part: only while the CLI is in front (its live items, moves and live list). */
  interface Console {
    live: Execution[];
    stubs: MoveStub[];
    machines: ConsoleMachine[];
    liveSessionOf: (executionId: string) => string | undefined;
    /** Activating an item brings it into view wherever it lives. */
    onGoTo: (target: { executionId?: string; daemonProcessId?: string }) => void;
    /** Stop a running row (the live list's Stop; guarded for an interactive terminal). */
    onStop?: (executionId: string) => void;
  }

  interface Props {
    busy?: Busy | null;
    cli?: Console | null;
    entryAtTop?: boolean;
    /** The scroller under the corner: while it scrolls, the corner fades. */
    scroller?: () => HTMLElement | undefined;
    /** Where the keyboard goes on Esc. */
    onLeave?: () => void;
  }

  let { busy = null, cli = null, entryAtTop = false, scroller, onLeave }: Props = $props();

  let listOpen = $state(false);
  let confirmStop = $state<string | null>(null);
  let hovered = $state(false);
  let focused = $state(false);
  let scrolling = $state(false);
  let cornerEl = $state<HTMLDivElement | undefined>(undefined);

  const now = $derived(activityClock.now);
  const home = $derived(cli?.machines.find((m) => m.home));
  function machineOf(hostKey: string | undefined): ConsoleMachine | undefined {
    return cli?.machines.find((m) => m.hostKey === (hostKey ?? home?.hostKey)) ?? home;
  }

  type Target = { executionId?: string; daemonProcessId?: string };
  const targets = new Map<string, Target>();

  const items = $derived.by((): StripItem[] => {
    targets.clear();
    if (!cli) return [];
    const out: StripItem[] = [];
    for (const e of cli.live) {
      const daemon = processActivity.get(cli.liveSessionOf(e.id));
      const m = machineOf(e.hostKey);
      out.push({
        key: `x:${e.id}`, name: cleanLine(e.command, 40) || 'command',
        state: executionShelfState(e, daemon, undefined, now),
        machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '', startedAt: e.startTime.getTime()
      });
      targets.set(`x:${e.id}`, { executionId: e.id });
    }
    for (const s of cli.stubs) {
      if (s.endedAt) continue;
      const daemon = processActivity.get(s.daemonProcessId);
      const m = machineOf(s.hostKey);
      out.push({
        key: `m:${s.daemonProcessId}`, name: s.name,
        state: daemon?.state === 'needs-input' ? 'needs-input' : daemon?.state === 'idle' ? 'ready' : 'working',
        machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '',
        place: s.place.kind === 'desktop' ? s.place.desktopName ?? 'another desktop' : s.place.kind === 'dock' ? 'dock' : 'pane',
        startedAt: 0
      });
      targets.set(`m:${s.daemonProcessId}`, { daemonProcessId: s.daemonProcessId });
    }
    return out;
  });

  const names = $derived(distinctNames(items));
  const undo = $derived(cli ? consoleMoves.undoOffer : null);
  // Up to three needs-you buttons; past that, the first and `+N need you` (the strip's needs-you cluster rule).
  const needs = $derived(layoutStrip(items, 3));
  const visible = $derived(cornerVisible({ busy, needsYou: needs.needsYouCount, undo: !!undo, listOpen: listOpen && items.length > 0 }));
  const faded = $derived(cornerFaded({ scrolling, hovered, focused, needsYou: needs.needsYouCount }));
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
    const t = targets.get(key);
    if (t) cli?.onGoTo(t);
  }

  function isInteractive(executionId: string): boolean {
    return !!cli?.live.some((e) => e.id === executionId && e.outputs.some((o) => o.type === 'pty'));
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

  /** The console header's count: the full live list. */
  export function openLiveList(): void { listOpen = !listOpen; }

  /** `Ctrl+Alt+L`: the corner takes the keyboard — a needs-you item first, else its first control; with nothing else
   *  showing, the live list opens. False when the pane has nothing live at all. */
  export function focusCorner(): boolean {
    if (!visible && items.length > 0) listOpen = true;
    if (!visible) return false;
    void tick().then(() => (cornerEl?.querySelector<HTMLElement>('[data-chip]') ?? focusables()[0])?.focus());
    return true;
  }
</script>

{#if visible}
  <div class="corner-anchor" class:bottom={edge === 'bottom'}>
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
      {#if busy}
        <div class="executing" data-testid="pane-busy" role="status">
          <span class="spinner" aria-hidden="true"></span>
          <span class="busy-text">{busyText(busy.queued)}</span>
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
        </div>
      {/if}
      {#if needs.needsYou.length > 0}
        <div class="needs-row">
          {#each needs.needsYou as item (item.key)}
            <button type="button" class="chip needs" data-chip data-testid="corner-needs-you" title={`Go to ${item.name}`} onclick={() => go(item.key)}>
              <span class="orb needs-input" aria-hidden="true">!</span>
              <span class="name">{names.get(item.key) ?? item.name}</span>
              {#if item.place}<span class="place">({item.place})</span>{/if}
              {#if needs.multiMachine}<span class="place">{item.machineLabel}</span>{/if}
            </button>
          {/each}
          {#if needs.needsYouMore > 0}<span class="more">+{needs.needsYouMore} need you</span>{/if}
        </div>
      {/if}
      {#if undo}
        <div class="undo" data-testid="corner-undo">
          <span>Moved {undo.stub.name} to {undo.stub.place.kind === 'desktop' ? undo.stub.place.desktopName ?? 'another desktop' : undo.stub.place.kind}</span>
          <button type="button" onclick={() => consoleMoves.undoLast()}>Undo (Ctrl+Alt+Z)</button>
          <button type="button" aria-label="Dismiss" onclick={() => consoleMoves.dismissOffer()}>✕</button>
        </div>
      {/if}
      {#if listOpen && items.length > 0}
        <div class="live-list" role="list" aria-label="Everything live in this console" data-testid="live-list">
          {#each items as item (item.key)}
            {@const t = targets.get(item.key)}
            <div class="live-row" role="listitem">
              <span class={`orb ${item.state}`} aria-hidden="true"></span>
              <span class="name">{names.get(item.key) ?? item.name}</span>
              <span class="state">{ACTIVITY_STATE_LABEL[item.state] ?? item.state}</span>
              <span class="where">{item.place ?? 'here'}{needs.multiMachine ? ` · ${item.machineLabel}` : ''}</span>
              <button type="button" data-testid="live-go" onclick={() => { listOpen = false; go(item.key); }}>Go</button>
              {#if t?.executionId && cli?.onStop}
                {#if confirmStop === t.executionId}
                  <span>Stop {item.name}?</span>
                  <button type="button" onclick={() => { cli?.onStop?.(t.executionId!); confirmStop = null; }}>Stop</button>
                  <button type="button" onclick={() => (confirmStop = null)}>Keep</button>
                {:else}
                  <button type="button" onclick={() => (isInteractive(t.executionId!) ? (confirmStop = t.executionId!) : cli?.onStop?.(t.executionId!))}>Stop</button>
                {/if}
              {/if}
            </div>
          {/each}
          <button type="button" class="close-list" onclick={() => (listOpen = false)}>Close</button>
        </div>
      {/if}
    </div>
  </div>
{/if}

<style>
  /* Zero height and sticky: pinned to the scroller's edge, taking no room in the list. */
  .corner-anchor {
    position: sticky;
    top: 0;
    height: 0;
    z-index: 6;
  }
  .corner-anchor.bottom {
    top: auto;
    bottom: 0;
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
  .corner-anchor.bottom .pane-corner {
    top: auto;
    bottom: 6px;
  }
  .pane-corner.faded {
    opacity: 0.25;
  }
  .executing,
  .needs-row,
  .undo {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: 6px;
  }
  .spinner {
    width: 10px;
    height: 10px;
    border: 2px solid var(--fg-secondary);
    border-top-color: transparent;
    border-radius: 50%;
    animation: spin 1s linear infinite;
  }
  @keyframes spin {
    to { transform: rotate(360deg); }
  }
  /* The motion tier (stores/motion.svelte.ts): calm holds a continuous spin; static stops every animation (global.css). */
  :global(:root[data-motion='calm']) .spinner { animation-play-state: paused; }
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
  .queue-stop-btn:hover:not(:disabled) { border-color: var(--stderr); }
  .queue-stop-btn:disabled { cursor: default; opacity: 0.6; }
  .queue-stop-btn.dismiss { color: var(--accent-yellow); border-color: var(--accent-yellow); }
  .chip {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    max-width: 220px;
    border-radius: 11px;
    white-space: nowrap;
  }
  .chip .name { overflow: hidden; text-overflow: ellipsis; }
  .chip.needs {
    border-color: var(--state-needs, #e5a50a);
    color: var(--state-needs, #e5a50a);
    font-weight: 600;
  }
  .place,
  .more {
    font-size: 11px;
    color: var(--fg-muted);
  }
  .orb {
    display: inline-block;
    width: 10px;
    height: 10px;
    border-radius: 50%;
    border: 1px solid var(--fg-muted);
    font-size: 9px;
    line-height: 9px;
    text-align: center;
  }
  .orb.stalled { border-style: dotted; }
  .orb.needs-input { border-color: var(--state-needs, #e5a50a); color: var(--state-needs, #e5a50a); }
  .live-list {
    display: flex;
    flex-direction: column;
    align-items: stretch;
    max-height: 40vh;
    overflow: auto;
    min-width: 280px;
  }
  .live-row {
    display: grid;
    grid-template-columns: 14px 1fr auto auto auto auto auto auto;
    align-items: center;
    gap: 8px;
    min-height: 30px;
  }
  .close-list { align-self: flex-end; margin-top: 4px; }
  @media (pointer: coarse) {
    button { min-height: 36px; }
  }
</style>
