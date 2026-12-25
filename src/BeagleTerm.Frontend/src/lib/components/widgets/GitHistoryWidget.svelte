<script lang="ts">
  /**
   * Before and after a rebase, side by side, worked out by the host before anything is changed.
   * Read-only: there is no Apply yet, and the view says so.
   */
  import { untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeRefill, panelArgs, refillRequest } from '$lib/stores/widget-refill';
  import { refillOnChange } from './git-watch';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import {
    barCells, count, extractHistory, fileStatus, layout, outcomeText, refusalText, requestedOnto, rowMiddle, title,
    GAP, ROW, type HistoryRow,
  } from './git-history';

  interface Props {
    data: Record<string, unknown>;
    client: GitClient;
    /** False while the hosting panel is frozen. */
    connected?: boolean;
    /** Hand a refreshed payload back to the panel, which owns `data`. */
    onData?: OnPanelData;
  }

  let { data, client, connected = true, onData }: Props = $props();

  /** The base asked for last; replies for an earlier one are dropped. Null = the host picks. */
  let wanted = $state<string | null>(untrack(() => requestedOnto(data)));
  let typed = $state('');
  let loading = $state(false);
  let loadError = $state<string | null>(null);
  let selected = $state<string | null>(null);
  let filesOpen = $state(false);
  let branchNames = $state<string[]>([]);
  let run = 0;
  let shown = untrack(() => requestedOnto(data));

  const preview = $derived(extractHistory(data));
  const base = $derived(preview?.onto ?? 'the new base');
  const columns = $derived(preview ? layout(preview) : null);
  const selectedRow = $derived(preview?.rows.find((r) => r.hash === selected) ?? null);
  const listId = `history-bases-${crypto.randomUUID()}`;

  // The panel can be re-pointed from outside (Preview rebase on another branch).
  $effect(() => {
    const next = requestedOnto(data);
    untrack(() => {
      if (next === shown) return;
      shown = next;
      if (next === wanted) return;
      // Newer than a preview this view still waits for.
      run++;
      loading = false;
      wanted = next;
    });
  });

  $effect(() => {
    if (!connected || !onData) return;
    const push = onData;
    return refillOnChange('gitHistory', client, () => ({ ...data, requestedOnto: wanted }), (next, read) => {
      if (requestedOnto(next) === wanted) push(next, read);
    });
  });

  async function load(onto: string | null): Promise<void> {
    const mine = ++run;
    const asked = nextRead();
    wanted = onto;
    loading = true;
    loadError = null;
    const args = panelArgs('gitHistory', { requestedOnto: onto });
    const request = refillRequest('gitHistory', args)!;
    const outcome = await client.call<Record<string, unknown>>(request.method, request.params);
    if (mine !== run) return;
    loading = false;
    if (outcome.ok) onData?.(normalizeRefill('gitHistory', outcome.value, args), { asked });
    else {
      // Still showing the earlier base, so that is the one to follow.
      wanted = requestedOnto(data);
      if (outcome.error.code !== 'aborted') loadError = outcome.error.message;
    }
  }

  function submitBase(event: SubmitEvent): void {
    event.preventDefault();
    if (typed.trim()) void load(typed.trim());
  }

  async function loadBranchNames(): Promise<void> {
    if (branchNames.length || !connected) return;
    const outcome = await client.call<{ branches?: { name: string; isCurrent: boolean }[] }>('git:branches', { all: true });
    if (outcome.ok) branchNames = (outcome.value.branches ?? []).filter((b) => !b.isCurrent).map((b) => b.name);
  }

  function select(row: HistoryRow): void {
    selected = selected === row.hash ? null : row.hash;
  }

  function path(from: number, to: number): string {
    const [a, b] = [rowMiddle(from), rowMiddle(to)];
    return `M0 ${a} C50 ${a} 50 ${b} 100 ${b}`;
  }
</script>

{#snippet commitRow(row: HistoryRow, side: 'before' | 'after')}
  <button
    type="button"
    class="commit {side === 'after' ? row.outcome : ''}"
    class:selected={selected === row.hash}
    class:left-out={side === 'before' && row.outcome === 'already-there'}
    aria-pressed={selected === row.hash}
    title={row.subject}
    onclick={() => select(row)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {#if side === 'before'}
        <code>{row.hash.slice(0, 7)}</code>
        {#if row.onRemote}<span>pushed</span>{/if}
        {#if row.outcome === 'already-there'}<span>{outcomeText(row, base)}</span>{/if}
        {#each row.branches as name}<span class="chip">{name}</span>{/each}
      {:else}
        <span class="outcome">{outcomeText(row, base)}</span>
      {/if}
    </span>
  </button>
{/snippet}

<div class="git-history" role="region" aria-label="Rebase preview" style:--row="{ROW}px" style:--gap="{GAP}px">
  <form class="base" onsubmit={submitBase}>
    <span class="where">
      Put {#if preview?.branch}<code>{preview.branch}</code>{:else}my commits{/if} on
      {#if preview?.onto}<code>{preview.onto}</code>{/if}
    </span>
    <input
      type="text"
      list={listId}
      bind:value={typed}
      placeholder="another branch, tag or commit"
      aria-label="Put my commits on another branch, tag or commit"
      disabled={!connected}
      onfocus={loadBranchNames}
    />
    <datalist id={listId}>{#each branchNames as name}<option value={name}></option>{/each}</datalist>
    <button type="submit" disabled={!connected || loading || !typed.trim()}>Preview</button>
    {#if wanted !== null}
      <button type="button" disabled={!connected || loading} onclick={() => { typed = ''; void load(null); }}>Main branch</button>
    {/if}
    <span class="updating" aria-live="polite">{loading ? 'Working it out…' : ''}</span>
  </form>

  {#if loadError}<div class="problem" role="alert">{loadError}</div>{/if}

  {#if !preview}
    <div class="empty">Working out the result…</div>
  {:else if preview.refusal}
    <div class="problem" role="status">{refusalText(preview)}</div>
  {:else}
    <h3>{title(preview)}</h3>
    {#if preview.commitCount > 0 && preview.newOnBase > 0}
      <div class="bar">
        {#each barCells(preview) as cell (cell.id)}
          <div class="cell {cell.tone}" data-cell={cell.id}>
            <span class="label">{cell.label}</span>
            <span class="value">{cell.value}</span>
            {#if cell.id === 'files' && preview.fileCount > 0}
              <button type="button" aria-expanded={filesOpen} onclick={() => (filesOpen = !filesOpen)}>{filesOpen ? 'Hide' : 'See'}</button>
            {/if}
          </div>
        {/each}
      </div>
      <p class="note">Preview only: nothing has been changed, and this view cannot apply the result yet.</p>

      {#if filesOpen && preview.files}
        <ul class="files">
          {#each preview.files as file (file.path)}<li><span class="status">{fileStatus(file.status)}</span> <code>{file.path}</code></li>{/each}
          {#if preview.fileCount > preview.files.length}<li>and {count(preview.fileCount - preview.files.length, 'more file')}</li>{/if}
        </ul>
      {/if}

      {#if selectedRow}
        <div class="detail" aria-live="polite">
          <strong>{selectedRow.subject}</strong>
          <span>{selectedRow.author}, <code>{selectedRow.hash.slice(0, 7)}</code>: {outcomeText(selectedRow, base)}</span>
          {#if selectedRow.conflictFiles.length}
            <ul>{#each selectedRow.conflictFiles as file}<li><code>{file}</code></li>{/each}</ul>
          {/if}
        </div>
      {/if}

      {#if columns}
        <div class="columns">
          <section aria-label="Your branch now">
            <h4>Your branch now</h4>
            <div class="rows">
              {#each columns.before as row (row.hash)}{@render commitRow(row, 'before')}{/each}
              <div class="ground">Where your branch started</div>
            </div>
          </section>
          <svg
            aria-hidden="true"
            viewBox="0 0 100 {columns.before.length * (ROW + GAP)}"
            preserveAspectRatio="none"
            style:height="{columns.before.length * (ROW + GAP)}px"
          >
            {#each columns.joins as join (join.hash)}
              <path d={path(join.from, join.to)} class={join.outcome} class:selected={selected === join.hash} vector-effect="non-scaling-stroke" />
            {/each}
          </svg>
          <section aria-label="After the rebase">
            <h4>After the rebase</h4>
            <div class="rows">
              {#each columns.after as row (row.hash)}{@render commitRow(row, 'after')}{/each}
              <div class="ground">{count(preview.newOnBase, 'new commit')} from {base}</div>
            </div>
          </section>
        </div>
      {/if}
    {/if}
  {/if}
</div>

<style>
  .git-history {
    padding: 8px 10px;
    font-size: calc(12 * var(--px));
    color: var(--text-primary);
    overflow: auto;
  }
  .base { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  input {
    flex: 0 1 220px;
    min-width: 0;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 2px 6px;
  }
  .base button, .cell button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible, input:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .updating, .empty, .meta, .label, .note, h4, .ground { color: var(--text-muted); }
  .empty { padding: 16px 0; }
  .problem { margin-top: 8px; padding: 6px 8px; border: 1px solid var(--intent-warning); border-radius: 4px; }
  h3 { margin: 10px 0 6px; font-size: calc(14 * var(--px)); }
  h4 { margin: 0 0 6px; font-size: calc(11 * var(--px)); }
  .bar { display: flex; flex-wrap: wrap; gap: 6px; }
  .cell {
    display: grid;
    grid-template-columns: auto auto;
    column-gap: 8px;
    padding: 4px 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
  }
  .cell .label { grid-column: 1; font-size: calc(11 * var(--px)); }
  .cell .value { grid-column: 1; font-weight: 600; }
  .cell button { grid-column: 2; grid-row: 1 / span 2; align-self: center; }
  .cell.warn { border-color: var(--intent-warning); }
  .cell.warn .value { color: var(--intent-warning); }
  .cell.good .value { color: var(--intent-success); }
  .note { margin: 6px 0 10px; }
  .files, .detail ul { margin: 0 0 10px; padding-left: 16px; max-height: 180px; overflow: auto; }
  .files .status { display: inline-block; min-width: 60px; color: var(--text-muted); }
  .detail { display: grid; gap: 2px; margin-bottom: 10px; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
  .columns { display: grid; grid-template-columns: minmax(0, 1fr) 48px minmax(0, 1fr); align-items: end; }
  /* The columns differ in length, so they are read, and joined, from the top. */
  .columns > * { align-self: start; }
  svg { width: 100%; margin-top: calc(11 * var(--px) * 1.4 + 6px); }
  h4 { line-height: 1.4; }
  .rows { display: grid; gap: var(--gap); }
  .commit, .ground { box-sizing: border-box; height: var(--row); border-radius: 4px; padding: 4px 8px; min-width: 0; overflow: hidden; }
  .commit {
    display: grid;
    align-content: center;
    gap: 2px;
    width: 100%;
    text-align: left;
    background: var(--surface-raised);
    color: inherit;
    border: 1px solid var(--border);
    font: inherit;
    cursor: pointer;
  }
  .commit.selected { background: var(--surface-selected); border-color: var(--intent-info); }
  .commit.conflict { border-color: var(--intent-warning); }
  .commit.conflict .outcome { color: var(--intent-warning); }
  .commit.unknown, .ground { border-style: dashed; }
  .commit.left-out .subject { text-decoration: line-through; }
  .ground { display: flex; align-items: center; border: 1px dashed var(--border); }
  .subject, .meta { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .subject { font-weight: 600; }
  .meta { display: flex; gap: 8px; font-size: calc(11 * var(--px)); }
  .meta .outcome { overflow: hidden; text-overflow: ellipsis; }
  .chip { border: 1px solid var(--border-strong); border-radius: 8px; padding: 0 6px; }
  path { fill: none; stroke: var(--border-strong); stroke-width: 1.5; }
  path.conflict { stroke: var(--intent-warning); }
  path.unknown { stroke-dasharray: 4 4; }
  path.selected { stroke: var(--intent-info); stroke-width: 2.5; }
</style>
