<script lang="ts">
  import { leaderStore } from '$lib/stores/leader.svelte';
  /**
   * Go to any terminal on any desktop: one list, filtered by what it is doing and by text. The
   * point is the glance-and-route loop — see which agents need you, jump to one — so each row
   * is marked with its state, one press filters to a state, and each carries the program's own status line.
   *
   * Below the terminals, registered SEARCH SOURCES add sections for the active desktop's code
   * project (symbols, content, panel commands, plugin sources). They are asked only once a query is
   * typed, debounced, each superseded search aborted; each source is capped so they sit beside the
   * terminals without drowning them, and none is asked while a state filter is on — those filter
   * terminals, and a code hit has no state.
   */
  import { onMount, untrack } from 'svelte';
  import {
    onSearchSourcesChange, runSearchSources, searchSources,
    type SearchActivate, type SearchHit, type SearchProject, type SearchSection
  } from '$lib/utils/search-sources';
  import type { Desktop } from '$lib/types/desktop';
  import type { ActivateRef } from '$lib/utils/rail-nodes';
  import ConsoleIcon from './ConsoleIcon.svelte';
  import { gotoLookups } from '$lib/utils/goto-lookups';
  import {
    GOTO_STATE_LABEL,
    GOTO_STATE_ORDER,
    buildGotoEntries,
    countByState,
    filterGotoEntries,
    gotoWhere,
    GOTO_ORB,
    type GotoState
  } from '$lib/utils/goto-entries';

  interface Props {
    desktops: Desktop[];
    activeDesktopId: string | null;
    onGoto: (activate: ActivateRef) => void;
    onClose: () => void;
    /** States to start filtered to; empty or absent shows every terminal. */
    initialStates?: GotoState[];
    /** Text to start with: the rail filter's query when its no-match state hands over (§4.4). */
    initialQuery?: string;
    /** The active desktop's code project, resolved once on open. Absent: no project sources. */
    resolveProject?: () => Promise<SearchProject | null>;
    /** Perform a source hit. The overlay closes itself afterwards. */
    onActivate?: (activate: SearchActivate, project: SearchProject | null) => void;
    /** Debounce before asking sources, in ms. */
    searchDelayMs?: number;
  }

  let {
    desktops, activeDesktopId, onGoto, onClose, initialStates = [], initialQuery = '',
    resolveProject, onActivate, searchDelayMs = 150
  }: Props = $props();

  let query = $state(untrack(() => initialQuery));
  // Read once: the filter is the user's from then on, whatever the parent passes later.
  let states = $state<Set<GotoState>>(new Set(untrack(() => initialStates)));
  let selected = $state(0);
  let inputRef: HTMLInputElement;
  let listRef: HTMLDivElement;

  const lookups = gotoLookups();
  const entries = $derived(buildGotoEntries(desktops, activeDesktopId, lookups));
  const counts = $derived(countByState(entries));
  const visible = $derived(filterGotoEntries(entries, query, states));

  let project = $state<SearchProject | null>(null);
  let sections = $state<SearchSection[]>([]);
  let sourcesVersion = $state(0);
  /** Selectable source hits, in display order, after the terminals. */
  const hitRows = $derived(sections.flatMap((s) => s.hits.filter((h) => h.activate)));
  const rowCount = $derived(visible.length + hitRows.length);
  const current = $derived(Math.min(selected, Math.max(0, rowCount - 1)));

  let destroyed = false;
  onMount(() => {
    inputRef?.focus();
    const unsub = onSearchSourcesChange(() => { sourcesVersion++; });
    void resolveProject?.().then((p) => { if (!destroyed) project = p; }).catch(() => {});
    return () => {
      destroyed = true;
      unsub();
    };
  });

  // Sources: debounced, and every run aborts the one before it (and its requests, upstream).
  $effect(() => {
    const q = query.trim();
    const p = project;
    const filtering = states.size > 0;
    void sourcesVersion;
    const controller = new AbortController();
    if (filtering || !q) {
      sections = [];
      return () => controller.abort();
    }
    const timer = setTimeout(() => {
      void runSearchSources(searchSources(), { query: q, project: p, signal: controller.signal }, (next) => {
        if (!controller.signal.aborted && !destroyed) sections = next;
      });
    }, searchDelayMs);
    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  });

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
    if (index < visible.length) {
      const e = visible[index];
      if (e) onGoto(e.activate);
      return;
    }
    const hit = hitRows[index - visible.length];
    if (hit?.activate) activate(hit);
  }

  function activate(hit: SearchHit) {
    if (!hit.activate) return;
    onActivate?.(hit.activate, project);
    onClose();
  }

  const rowIndex = (hit: SearchHit) => visible.length + hitRows.indexOf(hit);

  function onKeydown(event: KeyboardEvent) {
    event.stopPropagation();
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (rowCount) selected = (current + 1) % rowCount;
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (rowCount) selected = (current - 1 + rowCount) % rowCount;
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
        // Alt+1..6 toggles the state filters, so the search box keeps the keyboard.
        if (event.altKey && /^[1-6]$/.test(event.key)) {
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
      {#each visible as e, i (e.key)}
        <button
          type="button"
          class="row"
          class:selected={i === current}
          role="option"
          aria-selected={i === current}
          tabindex="-1"
          onclick={() => go(i)}
        >
          {#if e.console}<span class="console" title={GOTO_STATE_LABEL[e.state]}><ConsoleIcon state={GOTO_ORB[e.state]} connecting={e.console.connecting} /></span>{:else}<span class="dot {e.state}" title={GOTO_STATE_LABEL[e.state]}></span>{/if}
          <span class="name">{e.name}</span>
          <span class="where">{[gotoWhere(e), e.desktopName].filter(Boolean).join(' · ')}</span>
          {#if e.detail}<span class="detail" title={e.detail}>{e.detail}</span>{/if}
        </button>
      {:else}
        {#if sections.length === 0}
          <div class="empty">{entries.length === 0 ? 'No terminals yet.' : 'Nothing matches.'}</div>
        {/if}
      {/each}
      {#each sections as section (section.sourceId)}
        <div class="section-label" role="presentation">
          {section.label}{#if project && section.sourceId.startsWith('code')}<span class="where">{' '}· {project.root.split(/[\\/]/).filter(Boolean).pop()}{project.hostLabel ? ` · ${project.hostLabel}` : ''}</span>{/if}
        </div>
        {#each section.hits as hit (hit.key)}
          {#if hit.activate}
            {@const i = rowIndex(hit)}
            <button
              type="button"
              class="row hit"
              class:selected={i === current}
              role="option"
              aria-selected={i === current}
              tabindex="-1"
              onclick={() => activate(hit)}
            >
              {#if hit.badge}<span class="badge">{hit.badge}</span>{/if}
              <span class="name">{hit.title}</span>
              {#if hit.subtitle}<span class="where">{hit.subtitle}</span>{/if}
              {#if hit.detail}<span class="detail" title={hit.detail}>{hit.detail}</span>{/if}
            </button>
          {:else}
            <div class="row info" role="note">
              <span class="name">{hit.title}</span>
              {#if hit.detail}<span class="hint">{hit.detail}</span>{/if}
            </div>
          {/if}
        {/each}
      {/each}
    </div>
    <div class="footer">Up/Down move · Enter go · Alt+1-6 filter by state · Esc close{project ? ' · searching code in this project' : ''}{leaderStore.chord === 'off' ? '' : ` · ${leaderStore.label} for the command menu`}</div>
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
    font-size: calc(14 * var(--px));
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
    font-size: calc(12 * var(--px));
    padding: 2px 10px;
    border: 1px solid var(--border-color);
    border-radius: 999px;
    background: none;
    color: var(--text-muted);
    cursor: pointer;
  }
  .chip.on { background-color: var(--bg-tertiary); color: var(--text-primary); }
  .chip .n { color: var(--text-subtle); font-variant-numeric: tabular-nums; }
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
    font-size: calc(13 * var(--px));
    color: var(--text-muted);
    text-align: left;
    cursor: pointer;
  }
  .row:hover { background-color: var(--bg-secondary); }
  .row.selected { background-color: var(--bg-tertiary); color: var(--text-primary); }
  .name { font-weight: 500; }
  .where { color: var(--text-subtle); }
  .detail {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    text-align: right;
    color: var(--text-subtle);
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; flex: none; background: var(--text-subtle); }
  /* Over the dots' column, so every name still starts at one line. */
  .console { flex: none; display: grid; margin: 0 -4px; }
  .dot.needs-input { background: var(--intent-warning, #d4a017); }
  .dot.working { background: var(--intent-success, #2e9e5b); }
  .dot.disconnected { background: var(--intent-error, #d14343); }
  .dot.unverified { background: transparent; box-shadow: inset 0 0 0 1px var(--text-muted, #888); }
  .dot.exited { opacity: 0.4; }
  .empty { padding: 16px; text-align: center; color: var(--text-subtle); }
  .section-label {
    padding: 8px 16px 2px;
    font-size: calc(11 * var(--px));
    text-transform: uppercase;
    letter-spacing: 0.04em;
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    margin-top: 4px;
  }
  .section-label .where { text-transform: none; letter-spacing: 0; }
  .badge {
    flex: none;
    font-size: calc(10 * var(--px));
    padding: 0 6px;
    border-radius: 3px;
    background-color: var(--bg-tertiary);
    color: var(--text-muted);
  }
  .row.hit .name { font-family: var(--font-mono); font-size: calc(12 * var(--px)); }
  .row.info { cursor: default; color: var(--text-subtle); flex-wrap: wrap; }
  .row.info .hint { font-size: calc(11 * var(--px)); color: var(--text-muted); }
  .footer {
    padding: 8px 16px;
    font-size: calc(11 * var(--px));
    color: var(--text-subtle);
    border-top: 1px solid var(--border-color);
    text-align: center;
  }
</style>
