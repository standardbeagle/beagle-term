<script lang="ts" module>
  import type { MoveStub } from '$lib/stores/console-moves.svelte';

  /** An item that left the console and still runs: where it is now, and whether it is on this desktop (it can come back). */
  export interface MovedItem {
    stub: MoveStub;
    place: MoveStub['place'];
    here: boolean;
  }
</script>

<script lang="ts">
  /**
   * A pane's corner: the status that has no other home, floating over the output area's corner, never a row between
   * the output and the command bar (utils/pane-corner.ts says what it carries and why). It is a zero-height sticky
   * anchor in the scroller, so it takes no layout: the output's last line sits directly on the bar. The busy tab's
   * queue controls are not here: they sit at the command bar's end, where they never cover a block's own Stop.
   *
   * Away from the newest output (top corner with the entry at the bottom, bottom corner with it at the top), faded
   * while the output under it scrolls, reachable by keyboard (`Ctrl+Alt+L` lands here; `←`/`→` move, `Esc` leaves).
   */
  import { tick, untrack } from 'svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import type { WaitingRow } from '$lib/stores/console-ui.svelte';
  import { executionShelfState, cleanLine } from '$lib/utils/live-shelf';
  import { distinctNames, layoutStrip } from '$lib/utils/live-strip';
  import { terminalLabel } from '$lib/utils/terminal-label';
  import LiveList, { type LiveListItem } from './LiveList.svelte';
  import { cornerEdge, cornerFaded, cornerVisible, CORNER_FADE_MS } from '$lib/utils/pane-corner';
  import type { ConsoleMachine } from '$lib/utils/console-target';
  import type { Execution } from '$lib/types/terminal';

  /** The console's part: only while the CLI is in front (its live items, moves and live list). */
  interface Console {
    live: Execution[];
    /** Its items that moved out and still run, with where each is now. */
    moved: MovedItem[];
    /** Commands accepted for a machine that is not up yet: nothing runs, so they are no live item. */
    waiting?: WaitingRow[];
    machines: ConsoleMachine[];
    liveSessionOf: (executionId: string) => string | undefined;
    /** Activating an item brings it into view wherever it lives. */
    onGoTo: (target: { executionId?: string; daemonProcessId?: string }) => void;
    /** Stop a running row (the live list's Stop; guarded for an interactive terminal). */
    onStop?: (executionId: string) => void;
    onBringBack?: (stub: MoveStub) => void;
  }

  interface Props {
    cli?: Console | null;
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
  const home = $derived(cli?.machines.find((m) => m.home));
  function machineOf(hostKey: string | undefined): ConsoleMachine | undefined {
    return cli?.machines.find((m) => m.hostKey === (hostKey ?? home?.hostKey)) ?? home;
  }

  type Target = { executionId?: string; daemonProcessId?: string };
  const targets = new Map<string, Target>();

  /** What the daemon says of a terminal, as a list names it. */
  function labelOf(id: string | undefined, fallback: string) {
    const named = processActivity.nameOf(id);
    return terminalLabel({
      name: named?.name, nameSource: named?.nameSource, commandLine: named?.commandLine,
      agent: processActivity.get(id)?.agent, project: processActivity.placeOf(id)?.project?.name, fallback
    });
  }

  const items = $derived.by((): LiveListItem[] => {
    targets.clear();
    if (!cli) return [];
    const { onStop, onBringBack } = cli;
    const out: LiveListItem[] = [];
    for (const e of cli.live) {
      const id = cli.liveSessionOf(e.id);
      const m = machineOf(e.hostKey);
      // A terminal has a name of its own; a command is what was typed.
      const label = id ? labelOf(id, e.command) : { title: cleanLine(e.command.replace(/^\/x\s+/, ''), 40) || 'command', project: null, detail: e.command };
      out.push({
        key: `x:${e.id}`, group: 'here', name: label.title, project: label.project, detail: label.detail, activityId: id,
        state: executionShelfState(e, processActivity.get(id), undefined, now),
        machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '', startedAt: e.startTime.getTime(),
        ...(onStop ? { stop: { run: () => onStop(e.id), interactive: e.outputs.some((o) => o.type === 'pty') } } : {})
      });
      targets.set(`x:${e.id}`, { executionId: e.id });
    }
    for (const { stub: s, place, here } of cli.moved) {
      const daemon = processActivity.get(s.daemonProcessId);
      const m = machineOf(s.hostKey);
      const label = labelOf(s.daemonProcessId, s.name);
      out.push({
        key: `m:${s.daemonProcessId}`, group: place.kind === 'dock' ? 'docked' : 'moved',
        name: label.title, project: label.project, detail: label.detail, activityId: s.daemonProcessId,
        state: daemon?.state === 'needs-input' ? 'needs-input' : daemon?.state === 'working' ? 'working' : 'ready',
        machineNumber: m?.number ?? 1, machineLabel: m?.label ?? '',
        place: place.kind === 'desktop' ? place.desktopName ?? 'another desktop' : place.kind === 'dock' ? 'dock' : 'pane',
        startedAt: 0,
        ...(onBringBack ? { bringBack: { run: () => onBringBack(s), ...(here ? {} : { blocked: 'It is on another desktop: go to it and move it here first' }) } } : {})
      });
      targets.set(`m:${s.daemonProcessId}`, { daemonProcessId: s.daemonProcessId });
    }
    return out;
  });

  const names = $derived(distinctNames(items));
  const undo = $derived(cli ? consoleMoves.undoOffer : null);
  const waiting = $derived(cli?.waiting ?? []);
  // Up to three needs-you buttons; past that, the first and `+N need you` (the strip's needs-you cluster rule).
  const needs = $derived(layoutStrip(items, 3));
  const visible = $derived(cornerVisible({ needsYou: needs.needsYouCount, undo: !!undo, waiting: waiting.length, listOpen: listOpen && items.length > 0 }));
  const faded = $derived(cornerFaded({ scrolling, hovered, focused, needsYou: needs.needsYouCount + waiting.filter((w) => w.question).length }));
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

  /** `Ctrl+Alt+L`: the corner takes the keyboard — a needs-you item first, else its first control; with nothing else
   *  showing, the live list opens. False when the pane has nothing live at all. */
  export function focusCorner(): boolean {
    if (!visible && items.length > 0) listOpen = true;
    if (!visible) return false;
    void tick().then(() => (cornerEl?.querySelector<HTMLElement>('[data-chip]') ?? focusables()[0])?.focus());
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
      {#if needs.needsYou.length > 0}
        <div class="needs-row">
          {#each needs.needsYou as item (item.key)}
            <button type="button" class="chip needs" data-chip data-testid="corner-needs-you" title={`Go to ${item.name}`} onclick={() => go(item.key)}>
              <span class="orb needs-input" aria-hidden="true">!</span>
              <span class="name">{names.get(item.key) ?? item.name}</span>
              {#if item.project}<span class="place">{item.project}</span>{/if}
              {#if item.place}<span class="place">({item.place})</span>{/if}
              {#if needs.multiMachine}<span class="place">{item.machineLabel}</span>{/if}
            </button>
          {/each}
          {#if needs.needsYouMore > 0}<span class="more">+{needs.needsYouMore} need you</span>{/if}
        </div>
      {/if}
      {#if undo}
        <div class="undo" data-testid="corner-undo">
          <span title={undo.stub.name}>Moved {labelOf(undo.stub.daemonProcessId, undo.stub.name).title} to {undo.stub.place.kind === 'desktop' ? undo.stub.place.desktopName ?? 'another desktop' : undo.stub.place.kind}</span>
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
        <LiveList bind:this={list} {items} {names} multiMachine={needs.multiMachine}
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
  .needs-row,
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
  .waiting-row.asks { color: var(--tx-needs); }
  @media (pointer: coarse) {
    button { min-height: 36px; }
  }
</style>
