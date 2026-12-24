<script lang="ts">
  /**
   * Before and after a rebase, side by side, worked out by the host before anything is changed.
   * The right side can be edited: move, fold, drop, and back through every step. That edits a draft on
   * the host, never the repository: there is no Apply yet, and the view says so.
   */
  import { tick, untrack } from 'svelte';
  import type { GitClient } from '$lib/stores/git';
  import { normalizeRefill, panelArgs, refillRequest } from '$lib/stores/widget-refill';
  import { refillOnChange } from './git-watch';
  import { DraftEditor } from './history-draft.svelte';
  import { actionForKey, edit, leads, type Action } from './history-edit';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import {
    barCells, baseName, count, extractHistory, fateText, fileStatus, hasColumns, inPlace, layout, outcomeText, refusalText,
    requestedOnto, rowMiddle, title, GAP, ROW, type HistoryRow, type ResultRow,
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
  const draft = new DraftEditor(() => client, () => preview, () => void load(wanted), () => { run++; loading = false; });
  const plan = $derived(draft.plan);
  const base = $derived(preview ? baseName(preview) : 'the new base');
  const columns = $derived(preview && !preview.refusal && hasColumns(preview) ? layout(preview, plan) : null);
  const selectedRow = $derived(preview?.rows.find((r) => r.hash === selected) ?? null);
  /** The commit it would be part of, or null when it is left out. */
  const selectedResult = $derived(columns?.after.find((r) => r.sources.some((s) => s.hash === selected)) ?? null);
  const order = $derived(preview?.rows.map((r) => r.hash) ?? []);
  let root = $state<HTMLElement | null>(null);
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
      if (requestedOnto(next) === wanted && draft.accepts(extractHistory(next))) push(next, read);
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

  function select(event: MouseEvent, hash: string): void {
    // Not every engine focuses a clicked button, and the keys act on the focused commit.
    (event.currentTarget as HTMLElement).focus();
    selected = selected === hash ? null : hash;
  }

  const subjectOf = (hash: string): string => preview?.rows.find((r) => r.hash === hash)?.subject ?? '';
  const editFor = (action: Action, hash: string) =>
    connected && draft.editable ? edit(action, plan, hash, order, subjectOf) : null;

  function act(action: Action, hash: string, refocus: boolean): void {
    const made = editFor(action, hash);
    if (!made) return;
    const at = columns?.after.findIndex((r) => r.hash === hash) ?? -1;
    draft.edit(made);
    // A dropped commit has no row on the right any more: go on with the one that took its place.
    selected = action === 'drop' ? columns?.after[Math.min(at, columns.after.length - 1)]?.hash ?? hash
      : columns?.after.find((r) => r.sources.some((s) => s.hash === hash))?.hash ?? hash;
    if (refocus) void focusRow('after', selected);
  }

  /** A moved row is a moved element, which loses the focus. */
  async function focusRow(side: string, hash: string): Promise<void> {
    await tick();
    const row = root?.querySelector<HTMLElement>(`.commit[data-side="${side}"][data-hash="${hash}"]`);
    row?.focus();
    row?.scrollIntoView?.({ block: 'nearest' });
  }

  function onKeydown(event: KeyboardEvent): void {
    if (event.defaultPrevented || !(event.target instanceof Element) || event.target.matches('input')) return;
    const handled = keyed(event, event.target.closest<HTMLElement>('.commit'));
    if (!handled) return;
    event.preventDefault();
    event.stopPropagation();
  }

  function keyed(event: KeyboardEvent, row: HTMLElement | null): boolean {
    const key = event.key.toLowerCase();
    if ((event.ctrlKey || event.metaKey) && !event.altKey && (key === 'z' || (key === 'y' && !event.shiftKey))) {
      if (!connected || !preview?.draft) return false;
      draft.go(key === 'y' || event.shiftKey ? 1 : -1);
      return true;
    }
    if (!row) return false;
    const { hash, side } = row.dataset;
    if (!hash || !side) return false;
    const action = actionForKey(event);
    // Taken even where there is nothing to do, so the page does not scroll at the end of the list.
    if (action) { act(action, hash, true); return true; }
    if (event.ctrlKey || event.metaKey || event.altKey) return false;
    const by = key === 'j' || event.key === 'ArrowDown' ? 1 : key === 'k' || event.key === 'ArrowUp' ? -1 : 0;
    if (!by) return false;
    const list: { hash: string }[] = (side === 'after' ? columns?.after : columns?.before) ?? [];
    const next = list[list.findIndex((r) => r.hash === hash) + by];
    if (next) { selected = next.hash; void focusRow(side, next.hash); }
    return true;
  }

  function keepMine(): void {
    const mine = draft.refused?.mine;
    if (mine) draft.edit(mine);
  }

  function path(from: number, to: number): string {
    const [a, b] = [rowMiddle(from), rowMiddle(to)];
    return `M0 ${a} C50 ${a} 50 ${b} 100 ${b}`;
  }
</script>

{#snippet beforeRow(row: HistoryRow)}
  {@const fate = preview ? fateText(preview, plan, row) : null}
  <button
    type="button"
    class="commit"
    class:selected={selected === row.hash}
    class:left-out={fate !== null}
    data-side="before"
    data-hash={row.hash}
    aria-pressed={selected === row.hash}
    title={row.subject}
    onclick={(e) => select(e, row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      <code>{row.hash.slice(0, 7)}</code>
      {#if fate}<span class="fate">{fate}</span>{/if}
      {#if row.onRemote}<span>pushed</span>{/if}
      {#each row.branches as name}<span class="chip">{name}</span>{/each}
    </span>
  </button>
{/snippet}

{#snippet afterRow(row: ResultRow)}
  {@const isSelected = row.sources.some((s) => s.hash === selected)}
  <button
    type="button"
    class="commit {row.outcome}"
    class:selected={isSelected}
    data-side="after"
    data-hash={row.hash}
    aria-pressed={isSelected}
    title={row.subject}
    onclick={(e) => select(e, isSelected && selected ? selected : row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {#if row.sources.length > 1}<span>{row.sources.length - 1} folded in</span>{/if}
      <span class="outcome">{outcomeText(row, base)}</span>
    </span>
  </button>
{/snippet}

{#snippet action(kind: Action, text: string, keys: string | null)}
  <button
    type="button"
    disabled={!selected || !editFor(kind, selected)}
    title={keys ? `${text} (${keys})` : text}
    onclick={() => selected && act(kind, selected, false)}
  >{text}</button>
{/snippet}

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  class="git-history"
  role="region"
  aria-label="Rebase preview"
  bind:this={root}
  onkeydown={onKeydown}
  style:--row="{ROW}px"
  style:--gap="{GAP}px"
>
  <form class="base" onsubmit={submitBase}>
    <span class="where">
      Put {#if preview?.branch}<code>{preview.branch}</code>{:else}my commits{/if} on
      {#if preview?.onto}{#if inPlace(preview)}{base}{:else}<code>{base}</code>{/if}{/if}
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
    {#if preview?.draft && preview.mergeBase && !inPlace(preview) && preview.newOnBase > 0}
      <button
        type="button"
        disabled={!connected || loading}
        title="Edit your commits on the base they have now"
        onclick={() => { typed = ''; void load(preview.mergeBase); }}
      >Where it started</button>
    {/if}
    {#if wanted !== null}
      <button type="button" disabled={!connected || loading} onclick={() => { typed = ''; void load(null); }}>Main branch</button>
    {/if}
    <span class="updating" aria-live="polite">{loading || draft.updating ? 'Working it out…' : ''}</span>
  </form>

  {#if loadError ?? draft.error}<div class="problem" role="alert">{loadError ?? draft.error}</div>{/if}
  {#if draft.refused}
    <div class="problem refused" role="alert">
      <span>This draft was changed in another window first. You see that version now.</span>
      {#if draft.refused.mine}
        <button type="button" disabled={!connected || loading || !draft.editable} onclick={keepMine}>Use mine instead</button>
      {/if}
      <button type="button" onclick={() => (draft.refused = null)}>Keep this one</button>
    </div>
  {/if}

  {#if !preview}
    <div class="empty">Working out the result…</div>
  {:else if preview.refusal}
    <div class="problem" role="status">{refusalText(preview)}</div>
  {:else}
    <h3>{title(preview, plan)}</h3>
    {#if hasColumns(preview)}
      <div class="bar" class:updating={draft.updating}>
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
      {#if preview.draft?.gone}
        <p class="note">{count(preview.draft.gone, 'commit')} of this draft {preview.draft.gone === 1 ? 'is' : 'are'} no longer on your branch.</p>
      {/if}

      {#if filesOpen && preview.files}
        <ul class="files">
          {#each preview.files as file (file.path)}<li><span class="status">{fileStatus(file.status)}</span> <code>{file.path}</code></li>{/each}
          {#if preview.fileCount > preview.files.length}<li>and {count(preview.fileCount - preview.files.length, 'more file')}</li>{/if}
        </ul>
      {/if}

      {#if preview.draft && draft.names.length}
        <div class="versions" role="group" aria-label="Versions of this draft">
          <button type="button" title="Undo (Ctrl+Z)" disabled={!connected || draft.at === 0} onclick={() => draft.go(-1)}>Undo</button>
          <button type="button" title="Redo (Ctrl+Shift+Z)" disabled={!connected || draft.at === draft.names.length} onclick={() => draft.go(1)}>Redo</button>
          <ol>
            {#each ['As it is now', ...draft.names] as name, i}
              <li>
                <button
                  type="button"
                  class="version"
                  class:undone={i > draft.at}
                  aria-current={i === draft.at ? 'step' : undefined}
                  title={name}
                  disabled={!connected}
                  onclick={() => draft.goTo(i)}
                >{name}</button>
              </li>
            {/each}
          </ol>
        </div>
      {/if}

      {#if selectedRow}
        {@const fate = fateText(preview, plan, selectedRow)}
        <div class="detail">
          <strong>{selectedRow.subject}</strong>
          <span>
            {selectedRow.author}, <code>{selectedRow.hash.slice(0, 7)}</code>:
            {fate ?? outcomeText(selectedResult ?? selectedRow, base)}
          </span>
          {#if selectedResult?.conflictFiles.length}
            <ul>{#each selectedResult.conflictFiles as file}<li><code>{file}</code></li>{/each}</ul>
          {/if}
          {#if selectedResult && selectedResult.sources.length > 1 && leads(plan, selectedRow.hash)}
            <span>Folded in: {selectedResult.sources.slice(1).map((s) => s.subject).join(', ')}</span>
          {/if}
          {#if preview.draft}
            <div class="actions" role="group" aria-label="Change this commit">
              {#if leads(plan, selectedRow.hash)}
                {@render action('up', 'Move up', 'Alt+K')}
                {@render action('down', 'Move down', 'Alt+J')}
                {@render action('fold', 'Fold into the one below', 'F')}
                {@render action('drop', 'Drop', 'D')}
              {:else}
                {@render action('back', plan.dropped.includes(selectedRow.hash) ? 'Put back' : 'Take out again', null)}
              {/if}
            </div>
          {/if}
        </div>
      {:else if preview.draft}
        <p class="note">Choose a commit to move it, fold it into another or drop it.</p>
      {/if}

      {#if columns}
        <div class="columns">
          <section aria-label="Your branch now">
            <h4>Your branch now</h4>
            <div class="rows">
              {#each columns.before as row (row.hash)}{@render beforeRow(row)}{/each}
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
              {#each columns.after as row (row.hash)}{@render afterRow(row)}{/each}
              <div class="ground">{preview.newOnBase ? `${count(preview.newOnBase, 'new commit')} from ${base}` : 'Where your branch started'}</div>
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
  .base button, .cell button, .actions button, .versions button, .refused button {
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
  .bar.updating { opacity: 0.5; }
  .refused, .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .versions { display: flex; align-items: center; gap: 6px; margin-bottom: 10px; }
  .versions ol { display: flex; gap: 4px; min-width: 0; margin: 0; padding: 2px; overflow-x: auto; list-style: none; }
  .versions .version { max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .versions .version[aria-current] { background: var(--surface-selected); border-color: var(--intent-info); }
  .versions .undone { color: var(--text-muted); border-style: dashed; }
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
  .commit.unknown, .commit.updating, .ground { border-style: dashed; }
  .commit.left-out .subject { text-decoration: line-through; }
  .ground { display: flex; align-items: center; border: 1px dashed var(--border); }
  .subject, .meta { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .subject { font-weight: 600; }
  .meta { display: flex; gap: 8px; font-size: calc(11 * var(--px)); }
  .meta .outcome, .meta .fate { overflow: hidden; text-overflow: ellipsis; }
  .chip { border: 1px solid var(--border-strong); border-radius: 8px; padding: 0 6px; }
  path { fill: none; stroke: var(--border-strong); stroke-width: 1.5; }
  path.conflict { stroke: var(--intent-warning); }
  path.unknown, path.updating { stroke-dasharray: 4 4; }
  path.selected { stroke: var(--intent-info); stroke-width: 2.5; }
</style>
