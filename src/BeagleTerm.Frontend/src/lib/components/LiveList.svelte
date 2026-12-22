<script lang="ts" module>
  import type { StripItem } from '$lib/utils/live-strip';

  /** Where a running item is now, which is how the list groups them. */
  export type LiveGroup = 'here' | 'docked' | 'moved';

  export interface LiveListItem extends StripItem {
    group: LiveGroup;
    /** The whole command line, for the tooltip. */
    detail?: string | null;
    /** The terminal the daemon describes: its last sign of life. */
    activityId?: string;
    /** Present when Stop applies (an item still in the console's list). */
    stop?: { run: () => void; interactive: boolean };
    /** Present for an item that moved out; `blocked` says why it cannot come back from where it is. */
    bringBack?: { run: () => void; blocked?: string };
  }

  export const LIVE_GROUPS: ReadonlyArray<{ id: LiveGroup; label: string }> = [
    { id: 'here', label: 'In this console' },
    { id: 'docked', label: 'Docked' },
    { id: 'moved', label: 'In another pane or desktop' }
  ];
</script>

<script lang="ts">
  /**
   * Everything the console started that is running, by where it is now: here, on the dock, in another pane or desktop
   * (docs/features/cli.md, "The console header"). It is the one place a program that left the console is listed; the
   * output holds none of it. An item that ends leaves by itself. `↑`/`↓` walk the rows, `←`/`→` a row's buttons.
   */
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { ACTIVITY_STATE_LABEL } from '$lib/utils/activity-state';
  import { dockOrb } from '$lib/utils/dock-tile';
  import ActivityAge from './ActivityAge.svelte';
  import StateOrb from './rail/StateOrb.svelte';

  interface Props {
    items: LiveListItem[];
    names: Map<string, string>;
    multiMachine: boolean;
    onGo: (key: string) => void;
    onClose: () => void;
  }

  let { items, names, multiMachine, onGo, onClose }: Props = $props();

  let confirmStop = $state<string | null>(null);
  let el = $state<HTMLDivElement | undefined>(undefined);
  const groups = $derived(LIVE_GROUPS.map((g) => ({ ...g, items: items.filter((i) => i.group === g.id) })).filter((g) => g.items.length > 0));

  /** Takes the keyboard: the first row's Go. */
  export function focusFirst(): void {
    el?.querySelector<HTMLElement>('[data-testid="live-go"]')?.focus({ preventScroll: true });
  }

  function onKey(e: KeyboardEvent): void {
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
    const rows = [...(el?.querySelectorAll<HTMLElement>('[data-testid="live-row"]') ?? [])];
    const at = rows.findIndex((r) => r.contains(document.activeElement));
    const next = at < 0 ? rows[0] : rows[Math.min(rows.length - 1, Math.max(0, at + (e.key === 'ArrowDown' ? 1 : -1)))];
    // The list's own keys: the output under it reads the arrows as its block cursor.
    e.preventDefault();
    e.stopPropagation();
    next?.querySelector<HTMLElement>('[data-testid="live-go"]')?.focus();
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="live-list" bind:this={el} data-testid="live-list" onkeydown={onKey}>
  {#each groups as g (g.id)}
    <section data-group={g.id} aria-label={g.label}>
      <h3>{g.label} <span class="n">{g.items.length}</span></h3>
      <ul>
        {#each g.items as item (item.key)}
          <li class="live-row" class:needs={item.state === 'needs-input'} data-testid="live-row" data-state={item.state}>
            <StateOrb state={dockOrb({ state: item.state, exited: false, agent: true })} size={12} />
            <span class="who" title={item.detail ?? undefined}>
              <span class="name">{names.get(item.key) ?? item.name}</span>
              {#if item.project}<span class="project">{item.project}</span>{/if}
            </span>
            <span class="state">{ACTIVITY_STATE_LABEL[item.state]}
              <ActivityAge why={processActivity.get(item.activityId)?.why} />
              {#if g.id === 'moved' && item.place}<span class="where">{item.place}</span>{/if}
              {#if multiMachine}<span class="where">{item.machineLabel}</span>{/if}
            </span>
            <span class="acts">
              {#if confirmStop === item.key && item.stop}
                <span>Stop it?</span>
                <button type="button" onclick={() => { item.stop?.run(); confirmStop = null; }}>Stop</button>
                <button type="button" onclick={() => (confirmStop = null)}>Keep</button>
              {:else}
                <button type="button" data-testid="live-go" onclick={() => onGo(item.key)}>Go to</button>
                {#if item.bringBack}
                  <button type="button" data-testid="live-bring-back" disabled={!!item.bringBack.blocked} title={item.bringBack.blocked}
                    onclick={item.bringBack.run}>Bring back</button>
                {/if}
                {#if item.stop}
                  <button type="button" onclick={() => (item.stop!.interactive ? (confirmStop = item.key) : item.stop!.run())}>Stop</button>
                {/if}
              {/if}
            </span>
          </li>
        {/each}
      </ul>
    </section>
  {/each}
  <button data-panel-close type="button" class="close-list" onclick={onClose}>Close</button>
</div>

<style>
  .live-list {
    display: flex;
    flex-direction: column;
    gap: 6px;
    width: min(520px, 100%);
    max-height: 50vh;
    overflow: auto;
  }
  section { min-width: 0; }
  h3 {
    margin: 2px 4px;
    font-size: var(--fs-label);
    font-weight: 600;
    color: var(--text-muted);
  }
  .n { font-weight: 400; font-variant-numeric: tabular-nums; }
  ul { list-style: none; margin: 0; padding: 0; }
  .live-row {
    display: grid;
    grid-template-columns: 14px minmax(0, 1fr) auto auto;
    align-items: center;
    gap: 8px;
    min-height: 30px;
    padding: 2px 4px;
    border-radius: 4px;
  }
  .live-row:hover,
  .live-row:focus-within { background: var(--surface-hover-scrim); }
  .who { display: flex; align-items: baseline; gap: 8px; min-width: 0; }
  .name,
  .project { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .name { flex: 0 1 auto; color: var(--text-primary); }
  /* The project is what tells two of an agent's terminals apart: a long title gives way to it, never the reverse. */
  .project { flex: 0 0 auto; max-width: 50%; font-weight: 600; color: var(--text-primary); order: -1; }
  .state { display: inline-flex; align-items: baseline; gap: 6px; color: var(--text-muted); white-space: nowrap; }
  .needs .state { color: var(--tx-needs); font-weight: 600; }
  .where { color: var(--text-muted); font-weight: 400; }
  .acts { display: inline-flex; align-items: center; gap: 4px; }
  button {
    padding: 2px 8px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font: inherit;
    cursor: pointer;
  }
  button:hover:not(:disabled) { color: var(--fg-primary); border-color: var(--accent-blue); }
  button:focus-visible { outline: 1px solid var(--border-focus); outline-offset: 1px; }
  button:disabled { opacity: 0.5; cursor: default; }
  .close-list { align-self: flex-end; }
  /* A phone: the state goes under the name, so the name keeps the row. */
  @media (max-width: 600px) {
    .live-row { grid-template-columns: 14px minmax(0, 1fr) auto; }
    .state { grid-column: 2; grid-row: 2; }
    .acts { grid-column: 3; grid-row: 1 / span 2; }
  }
  @media (pointer: coarse) { button { min-height: 36px; } }
</style>
