<script lang="ts">
  /**
   * The CLI's live strip (docs/features/cli.md, Decision 3), between the entry and the list: what the CLI started
   * that is still alive — including what was moved to a pane, the dock or another desktop — where it is, and whether
   * it needs you. Layout rules are in utils/live-strip.ts; states come from the activity vocabulary.
   *
   * The undo offer for the last move shares the strip (it takes the `+N` zone's place), and nothing transient floats
   * over the list.
   */
  import { untrack } from 'svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { consoleMoves, type MoveStub } from '$lib/stores/console-moves.svelte';
  import { executionShelfState, cleanLine } from '$lib/utils/live-shelf';
  import { countText, distinctNames, layoutStrip, runningFor, type StripItem } from '$lib/utils/live-strip';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import type { ConsoleMachine } from '$lib/utils/console-target';
  import type { Execution } from '$lib/types/terminal';

  interface Props {
    /** The CLI's rows still running (its list's live items). */
    live: Execution[];
    stubs: MoveStub[];
    machines: ConsoleMachine[];
    liveOnly: boolean;
    onToggleFilter: () => void;
    /** Activating a chip brings the item into view wherever it lives. */
    onGoTo: (target: { executionId?: string; daemonProcessId?: string }) => void;
    liveSessionOf: (executionId: string) => string | undefined;
    /** Stop a running row (the full list's Stop; guarded for an interactive terminal). */
    onStop?: (executionId: string) => void;
    touch?: boolean;
  }

  let { live, stubs, machines, liveOnly, onToggleFilter, onGoTo, liveSessionOf, onStop, touch = false }: Props = $props();

  // The full live list: every item with its state, machine and place, Go and Stop. Opened by the count.
  let listOpen = $state(false);
  let confirmStop = $state<string | null>(null);
  export function openLiveList(): void { listOpen = true; }
  function isInteractive(executionId: string): boolean {
    return live.some((e) => e.id === executionId && e.outputs.some((o) => o.type === 'pty'));
  }

  let width = $state(800);
  let stripEl = $state<HTMLDivElement | undefined>(undefined);
  const now = $derived(activityClock.now);
  const home = $derived(machines.find((m) => m.home));
  function machineOf(hostKey: string | undefined): ConsoleMachine | undefined {
    return machines.find((m) => m.hostKey === (hostKey ?? home?.hostKey)) ?? home;
  }

  type Target = { executionId?: string; daemonProcessId?: string };
  const targets = new Map<string, Target>();

  const items = $derived.by((): StripItem[] => {
    targets.clear();
    const out: StripItem[] = [];
    for (const e of live) {
      const daemon = processActivity.get(liveSessionOf(e.id));
      const m = machineOf(e.hostKey);
      out.push({
        key: `x:${e.id}`, name: cleanLine(e.command, 40) || 'command',
        state: executionShelfState(e, daemon, undefined, now),
        machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '', startedAt: e.startTime.getTime()
      });
      targets.set(`x:${e.id}`, { executionId: e.id });
    }
    for (const s of stubs) {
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
  const undo = $derived(consoleMoves.undoOffer);
  // The filter and the count are laid out first; then +N; then the chips in the room left.
  const slots = $derived(width < 520 ? 0 : Math.max(1, Math.floor((width - 320 - (undo ? 260 : 0)) / 150)));
  const layout = $derived(layoutStrip(items, slots));

  $effect(() => {
    if (items.length === 0) return;
    return untrack(() => activityClock.acquire());
  });

  function go(key: string): void {
    const t = targets.get(key);
    if (t) onGoTo(t);
  }

  function onKey(e: KeyboardEvent): void {
    const chips = [...(stripEl?.querySelectorAll<HTMLElement>('[data-chip]') ?? [])];
    const at = chips.indexOf(document.activeElement as HTMLElement);
    if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
      e.preventDefault();
      chips[(at + (e.key === 'ArrowRight' ? 1 : -1) + chips.length) % chips.length]?.focus();
    } else if (e.key === 'f') {
      e.preventDefault();
      onToggleFilter();
    }
  }

  /** `Ctrl+Alt+L`: the strip takes the keyboard. */
  export function focusStrip(): boolean {
    const first = stripEl?.querySelector<HTMLElement>('[data-chip]');
    first?.focus();
    return !!first;
  }

  function chipText(item: StripItem): string {
    const parts = [names.get(item.key) ?? item.name];
    if (item.state !== 'working' && item.state !== 'needs-input') parts.push(ACTIVITY_STATE_LABEL[item.state] ?? item.state);
    if (item.state === 'working') {
      const t = runningFor(item.startedAt, now);
      if (item.startedAt && t) parts.push(t);
    }
    return parts.join(' ');
  }
</script>

{#if items.length > 0 || undo}
  <div
    bind:this={stripEl}
    bind:clientWidth={width}
    class="live-strip"
    class:touch
    role="toolbar"
    aria-label="Live in this console"
    tabindex="-1"
    data-testid="live-strip"
    onkeydown={onKey}
  >
    {#each layout.needsYou as item (item.key)}
      <button type="button" class="chip needs" data-chip data-testid="strip-needs-you" onclick={() => go(item.key)}>
        <span class="orb needs-input" aria-hidden="true">!</span>
        <span class="name">{names.get(item.key) ?? item.name}</span>
        {#if item.place}<span class="place">({item.place})</span>{/if}
        {#if layout.multiMachine}<span class="machine">{item.machineLabel}</span>{/if}
      </button>
    {/each}
    {#if layout.needsYouMore > 0}<span class="more">+{layout.needsYouMore} need you</span>{/if}
    {#each layout.groups as group (group.machineNumber)}
      {#if layout.multiMachine}<span class="group-label">{group.machineLabel}</span>{/if}
      {#each group.items as item (item.key)}
        <button type="button" class="chip" data-chip data-testid="strip-chip" title={item.name} onclick={() => go(item.key)}>
          <span class={`orb ${item.state}`} aria-hidden="true"></span>
          <span class="name">{chipText(item)}</span>
          {#if item.place}<span class="place">({item.place})</span>{/if}
        </button>
      {/each}
    {/each}
    {#if layout.disconnected > 0}<span class="chip off" data-testid="strip-disconnected">⊘ {layout.disconnected}</span>{/if}
    {#if undo}
      <span class="undo" data-testid="strip-undo">
        Moved {undo.stub.name} to {undo.stub.place.kind === 'desktop' ? undo.stub.place.desktopName ?? 'another desktop' : undo.stub.place.kind}
        <button type="button" onclick={() => consoleMoves.undoLast()}>Undo (Ctrl+Alt+Z)</button>
        <button type="button" aria-label="Dismiss" onclick={() => consoleMoves.dismissOffer()}>✕</button>
      </span>
    {:else if layout.overflow > 0}
      <span class="more" data-testid="strip-more">+{layout.overflow} more</span>
    {/if}
    <span class="spacer"></span>
    <span class="filter" role="group" aria-label="Filter the list">
      <button type="button" aria-pressed={!liveOnly} data-testid="filter-all" onclick={() => liveOnly && onToggleFilter()}>All</button>
      <span class="bar">│</span>
      <button type="button" aria-pressed={liveOnly} data-testid="filter-live" onclick={() => !liveOnly && onToggleFilter()}>Live</button>
    </span>
    <button type="button" class="count" data-testid="strip-count" aria-expanded={listOpen} onclick={() => (listOpen = !listOpen)}>{countText(layout)}</button>
  </div>
  {#if listOpen}
    <div class="live-list" role="listbox" aria-label="Everything live in this console" data-testid="live-list">
      {#each items as item (item.key)}
        {@const t = targets.get(item.key)}
        <div class="live-row" role="option" aria-selected="false">
          <span class={`orb ${item.state}`} aria-hidden="true"></span>
          <span class="name">{names.get(item.key) ?? item.name}</span>
          <span class="state">{ACTIVITY_STATE_LABEL[item.state] ?? item.state}</span>
          <span class="machine">{item.machineLabel}</span>
          <span class="where">{item.place ?? 'here'}</span>
          <button type="button" onclick={() => { listOpen = false; go(item.key); }}>Go</button>
          {#if t?.executionId && onStop}
            {#if confirmStop === t.executionId}
              <span>Stop {item.name}?</span>
              <button type="button" onclick={() => { onStop(t.executionId!); confirmStop = null; }}>Stop</button>
              <button type="button" onclick={() => (confirmStop = null)}>Keep</button>
            {:else}
              <button type="button" onclick={() => (isInteractive(t.executionId!) ? (confirmStop = t.executionId!) : onStop(t.executionId!))}>Stop</button>
            {/if}
          {/if}
        </div>
      {/each}
    </div>
  {/if}
{/if}

<style>
  .live-strip {
    display: flex;
    align-items: center;
    gap: 6px;
    height: 30px;
    padding: 0 var(--spacing-md, 12px);
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    border-top: 1px solid var(--border, #3c4043);
    overflow: hidden;
    flex-shrink: 0;
  }
  .live-strip.touch {
    height: 44px;
  }
  .chip {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    height: 22px;
    padding: 0 6px;
    border: 1px solid var(--border, #3c4043);
    border-radius: 11px;
    background: transparent;
    color: var(--fg-secondary, #c4c7c5);
    white-space: nowrap;
    cursor: pointer;
    max-width: 220px;
  }
  .touch .chip {
    height: 36px;
  }
  .chip .name {
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .chip.needs {
    border-color: var(--state-needs, #e5a50a);
    color: var(--state-needs, #e5a50a);
    font-weight: 600;
  }
  .chip.off {
    color: var(--state-off, #8a8f94);
    cursor: default;
  }
  .machine,
  .group-label,
  .place {
    font-size: 11px;
    color: var(--fg-muted, #9aa0a6);
  }
  .orb {
    display: inline-block;
    width: 10px;
    height: 10px;
    border-radius: 50%;
    border: 1px solid var(--fg-muted, #9aa0a6);
    font-size: 9px;
    line-height: 9px;
    text-align: center;
  }
  .orb.working {
    border-top-color: transparent;
    animation: turn 1s linear infinite;
  }
  .orb.stalled {
    border-style: dotted;
  }
  .orb.needs-input {
    border-color: var(--state-needs, #e5a50a);
    color: var(--state-needs, #e5a50a);
  }
  @keyframes turn {
    to { transform: rotate(360deg); }
  }
  @media (prefers-reduced-motion: reduce) {
    .orb.working { animation: none; }
  }
  .spacer {
    flex: 1;
  }
  .filter button,
  .undo button {
    background: transparent;
    border: 0;
    color: var(--fg-muted, #9aa0a6);
    cursor: pointer;
    padding: 0 2px;
  }
  .filter button[aria-pressed='true'] {
    color: var(--fg-secondary, #c4c7c5);
    text-decoration: underline;
  }
  .bar {
    color: var(--fg-faint, #6f7378);
  }
  .count {
    white-space: nowrap;
    background: transparent;
    border: 0;
    color: inherit;
    cursor: pointer;
    font: inherit;
  }
  .live-list {
    position: relative;
    display: flex;
    flex-direction: column;
    max-height: 40vh;
    overflow: auto;
    border-top: 1px solid var(--border, #3c4043);
    font-size: 12px;
  }
  .live-row {
    display: grid;
    grid-template-columns: 14px 1fr auto auto auto auto auto auto auto;
    align-items: center;
    gap: 8px;
    min-height: 32px;
    padding: 0 var(--spacing-md, 12px);
  }
  .touch .live-row {
    min-height: 44px;
  }
  .live-row button {
    background: transparent;
    border: 1px solid var(--border, #3c4043);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
  }
</style>
