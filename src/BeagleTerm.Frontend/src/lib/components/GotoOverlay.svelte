<script lang="ts">
  /**
   * Go to any terminal on any desktop: one list, filtered by what it is doing and by text. The
   * point is the glance-and-route loop — see which agents need you, jump to one — so the rows are
   * ordered by state (needing you first) and each carries the program's own status line.
   */
  import { onMount, untrack } from 'svelte';
  import type { Desktop } from '$lib/types/desktop';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { getConnectionKind, getHostname } from '$lib/utils/source';
  import {
    GOTO_STATE_LABEL,
    GOTO_STATE_ORDER,
    buildGotoEntries,
    countByState,
    filterGotoEntries,
    type GotoState
  } from '$lib/utils/goto-entries';

  interface Props {
    desktops: Desktop[];
    activeDesktopId: string | null;
    onGoto: (desktopId: string, processId: string) => void;
    onClose: () => void;
    /** States to start filtered to; empty or absent shows every terminal. */
    initialStates?: GotoState[];
  }

  let { desktops, activeDesktopId, onGoto, onClose, initialStates = [] }: Props = $props();

  let query = $state('');
  // Read once: the filter is the user's from then on, whatever the parent passes later.
  let states = $state<Set<GotoState>>(new Set(untrack(() => initialStates)));
  let selected = $state(0);
  let inputRef: HTMLInputElement;
  let listRef: HTMLDivElement;

  const entries = $derived(
    buildGotoEntries(desktops, activeDesktopId, {
      activity: (key) => processActivity.get(key),
      interruption: (id) => interruptions.forOwner(id),
      host: (p) =>
        getConnectionKind(p.sessionManagerId) !== 'local' ? getHostname(p.sessionManagerId) || undefined : undefined
    })
  );
  const counts = $derived(countByState(entries));
  const visible = $derived(filterGotoEntries(entries, query, states));
  const current = $derived(Math.min(selected, Math.max(0, visible.length - 1)));

  onMount(() => { inputRef?.focus(); });

  $effect(() => {
    void visible;
    listRef?.querySelector('.row.selected')?.scrollIntoView?.({ block: 'nearest' });
  });

  function toggle(state: GotoState) {
    const next = new Set(states);
    if (next.has(state)) next.delete(state); else next.add(state);
    states = next;
    selected = 0;
  }

  function go(index: number) {
    const e = visible[index];
    if (e) onGoto(e.desktopId, e.processId);
  }

  function onKeydown(event: KeyboardEvent) {
    event.stopPropagation();
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (visible.length) selected = (current + 1) % visible.length;
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (visible.length) selected = (current - 1 + visible.length) % visible.length;
        break;
      case 'Enter':
        event.preventDefault();
        go(current);
        break;
      case 'Escape':
        event.preventDefault();
        onClose();
        break;
      default:
        // Alt+1..5 toggles the state filters, so the search box keeps the keyboard.
        if (event.altKey && /^[1-5]$/.test(event.key)) {
          event.preventDefault();
          toggle(GOTO_STATE_ORDER[Number(event.key) - 1]);
        }
    }
  }
</script>

<div class="backdrop" onclick={onClose} role="presentation">
  <div
    class="card"
    role="dialog"
    aria-modal="true"
    aria-label="Go to terminal"
    tabindex="-1"
    onclick={(e) => e.stopPropagation()}
    onkeydown={onKeydown}
  >
    <input
      bind:this={inputRef}
      class="search"
      type="text"
      placeholder="Go to a terminal: type to search"
      aria-label="Search terminals"
      bind:value={query}
      oninput={() => { selected = 0; }}
    />
    <div class="chips" role="group" aria-label="Filter by state">
      {#each GOTO_STATE_ORDER as state, i (state)}
        <button
          type="button"
          class="chip {state}"
          class:on={states.has(state)}
          aria-pressed={states.has(state)}
          title="Alt+{i + 1}"
          onclick={() => toggle(state)}
        >
          {GOTO_STATE_LABEL[state]} <span class="n">{counts[state]}</span>
        </button>
      {/each}
    </div>
    <div class="list" bind:this={listRef} role="listbox" aria-label="Terminals">
      {#each visible as e, i (e.processId)}
        <button
          type="button"
          class="row"
          class:selected={i === current}
          role="option"
          aria-selected={i === current}
          tabindex="-1"
          onclick={() => go(i)}
        >
          <span class="dot {e.state}" title={GOTO_STATE_LABEL[e.state]}></span>
          <span class="name">{e.name}</span>
          <span class="where">{e.desktopName}{e.host ? ` · ${e.host}` : ''}</span>
          {#if e.detail}<span class="detail">{e.detail}</span>{/if}
        </button>
      {:else}
        <div class="empty">{entries.length === 0 ? 'No terminals yet.' : 'Nothing matches.'}</div>
      {/each}
    </div>
    <div class="footer">Up/Down move · Enter go · Alt+1-5 filter by state · Esc close</div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: flex-start;
    justify-content: center;
    padding-top: 12vh;
    background-color: var(--scrim-overlay);
  }
  .card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    width: min(640px, 92%);
    max-height: 70vh;
    display: flex;
    flex-direction: column;
    outline: none;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }
  .search {
    font: inherit;
    font-size: 14px;
    padding: 12px 16px;
    border: none;
    border-bottom: 1px solid var(--border-color);
    background: transparent;
    color: var(--text-primary);
    outline: none;
  }
  .chips { display: flex; flex-wrap: wrap; gap: 6px; padding: 8px 12px; border-bottom: 1px solid var(--border-color); }
  .chip {
    font: inherit;
    font-size: 12px;
    padding: 2px 10px;
    border: 1px solid var(--border-color);
    border-radius: 999px;
    background: none;
    color: var(--text-secondary);
    cursor: pointer;
  }
  .chip.on { background-color: var(--bg-tertiary); color: var(--text-primary); }
  .chip .n { color: var(--text-tertiary); font-variant-numeric: tabular-nums; }
  .list { overflow-y: auto; padding: 4px 0; }
  .row {
    display: flex;
    align-items: center;
    gap: 8px;
    width: 100%;
    padding: 6px 16px;
    border: none;
    background: none;
    font: inherit;
    font-size: 13px;
    color: var(--text-secondary);
    text-align: left;
    cursor: pointer;
  }
  .row:hover { background-color: var(--bg-secondary); }
  .row.selected { background-color: var(--bg-tertiary); color: var(--text-primary); }
  .name { font-weight: 500; }
  .where { color: var(--text-tertiary); }
  .detail {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    text-align: right;
    color: var(--text-tertiary);
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; flex: none; background: var(--text-tertiary); }
  .dot.needs-input { background: var(--intent-warning, #d4a017); }
  .dot.working { background: var(--intent-success, #2e9e5b); }
  .dot.disconnected { background: var(--intent-error, #d14343); }
  .dot.exited { opacity: 0.4; }
  .empty { padding: 16px; text-align: center; color: var(--text-tertiary); }
  .footer {
    padding: 8px 16px;
    font-size: 11px;
    color: var(--text-tertiary);
    border-top: 1px solid var(--border-color);
    text-align: center;
  }
</style>
