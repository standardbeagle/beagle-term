<script lang="ts">
  /** The branch as it is now and as it would be, newest first, with lines from each commit to what becomes of it. */
  import { type Plan, short } from './history-edit';
  import { markText, type Tester } from './history-test.svelte';
  import { partText } from './history-split';
  import {
    type HistoryPreview, count, fateText, type foldRuns, isRun, outcomeText, rowMiddle, whoseAnswers, GAP, ROW, type HistoryRow, type ResultRow,
    type Run
  } from './git-history';
  import type { createRowDrag } from './history-drag.svelte';

  interface Props {
    /** The lines of both lists; a run stands for several commits. */
    columns: ReturnType<typeof foldRuns>;
    preview: HistoryPreview;
    plan: Plan;
    base: string;
    /** Only the right list is shown. */
    folded: boolean;
    /** The right side is the branch as it is, while B is held. */
    peeking: boolean;
    /** Commits that only the list of now has. */
    leftOut: number;
    /** What is selected, with what is folded into it. */
    marked: ReadonlySet<string>;
    selected: string | null;
    drag: ReturnType<typeof createRowDrag>;
    /** The commits to fold, while the one they go into is being chosen. */
    picking: string[] | null;
    /** The commit whose changes go into another one, while that one is being chosen. */
    splitting: string | null;
    tester: Tester;
    markOf: (row: ResultRow) => ReturnType<Tester['markOf']>;
    onSelect: (event: MouseEvent, hash: string) => void;
    onOpen: (run: Run, side: string) => void;
    onCompare: (on: boolean) => void;
  }

  let {
    columns, preview, plan, base, folded, peeking, leftOut, marked, selected, drag, picking, splitting, tester, markOf,
    onSelect, onOpen, onCompare
  }: Props = $props();

  const rightTitle = $derived(peeking ? 'Your branch without changes' : 'After the rebase');

  function path(from: number, to: number): string {
    const [a, b] = [rowMiddle(from), rowMiddle(to)];
    return `M0 ${a} C50 ${a} 50 ${b} 100 ${b}`;
  }
</script>

<div class="columns" class:folded>
  {#if !folded}
  <section aria-label="Your branch now">
    <div class="head"><h4>Your branch now</h4><button type="button" title="Hide your branch as it is now (Shift+B)" onclick={() => onCompare(false)}>Hide</button></div>
    <div class="rows">
      {#each columns.before as row (row.hash)}{#if isRun(row)}{@render runLine(row, 'before')}{:else}{@render beforeRow(row)}{/if}{/each}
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
      <path d={path(join.from, join.to)} class={join.outcome} class:selected={marked.has(join.hash)} vector-effect="non-scaling-stroke" />
    {/each}
  </svg>
  {/if}
  <section aria-label={rightTitle}>
    <div class="head">
      <h4>{rightTitle}</h4>
      {#if folded && leftOut > 0 && !peeking}<span class="left">{count(leftOut, 'commit')} left out</span>{/if}
      {#if folded}<button type="button" title="Show your branch as it is now beside it (Shift+B)" onclick={() => onCompare(true)}>Compare with your branch now</button>{/if}
    </div>
    <div class="rows">
      {#each columns.after as row (row.hash)}{#if isRun(row)}{@render runLine(row, 'after')}{:else}{@render afterRow(row)}{/if}{/each}
      {#if drag.dropLine !== null}<div class="drop-line" style:top="{drag.dropLine}px"></div>{/if}
      <div class="ground">{preview.newOnBase && !peeking ? `${count(preview.newOnBase, 'new commit')} from ${base}` : 'Where your branch started'}</div>
    </div>
  </section>
</div>

{#snippet known(row: HistoryRow)}
  <code>{row.hash.slice(0, 7)}</code>
  {#if row.onRemote}<span>pushed</span>{/if}
  {#each row.branches as name}<span class="chip">{name}</span>{/each}
{/snippet}

{#snippet beforeRow(row: HistoryRow)}
  {@const fate = preview && !peeking ? fateText(preview, plan, row) : null}
  <button
    type="button"
    class="commit"
    class:selected={marked.has(row.hash)}
    class:left-out={fate !== null}
    data-side="before"
    data-hash={row.hash}
    aria-pressed={marked.has(row.hash)}
    title={row.subject}
    onclick={(e) => onSelect(e, row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {@render known(row)}
      {#if partText(plan, row.hash)}<span>{partText(plan, row.hash)}</span>{/if}
      {#if fate}<span class="fate">{fate}</span>{/if}
    </span>
  </button>
{/snippet}

{#snippet afterRow(row: ResultRow)}
  {@const mark = markOf(row)}
  {@const isSelected = row.sources.some((s) => marked.has(s.hash))}
  <button
    type="button"
    class="commit {row.outcome}"
    class:selected={isSelected}
    class:dragged={drag.hashes?.includes(row.hash) || picking?.includes(row.hash) || (splitting && row.sources.some((s) => s.hash === splitting))}
    data-side="after"
    data-hash={row.hash}
    aria-pressed={isSelected}
    title={row.subject}
    onpointerdown={(e) => drag.press(e, row.hash)}
    onclick={(e) => onSelect(e, selected && row.sources.some((s) => s.hash === selected) ? selected : row.hash)}
  >
    <span class="subject">{row.subject}</span>
    <span class="meta">
      {#if row.sources.length > 1}<span>{row.sources.length - 1} folded in</span>{/if}
      {#if partText(plan, row.hash)}<span>{partText(plan, row.hash)}</span>{/if}
      {#if row.reworded}<span>new message</span>{/if}
      {#if mark}<span class="mark {mark}">{markText(mark, tester.resultOf(row))}</span>{/if}
      <span class="outcome">{outcomeText(row, base, whoseAnswers(preview))}</span>
      {#if folded}{#each row.sources as source (source.hash)}{@render known(source)}{/each}{/if}
    </span>
  </button>
{/snippet}

{#snippet runLine(run: Run, side: 'before' | 'after')}
  {@const within = run.hashes.some((h) => marked.has(h))}
  <button
    type="button"
    class="commit run {side === 'after' ? run.outcome : ''}"
    class:selected={within}
    class:dragged={side === 'after' && (drag.hashes?.includes(run.hash) || picking?.includes(run.hash))}
    data-side={side}
    data-hash={run.hash}
    aria-expanded="false"
    title="Show these commits"
    onclick={() => onOpen(run, side)}
  >
    <span class="subject">{count(run.hashes.length, 'commit')}</span>
    <span class="meta">
      {#if side === 'after'}<span class="outcome">{outcomeText({ ...run, conflictFiles: [] }, base, whoseAnswers(preview))}</span>{/if}
      {#if side === 'before' || folded}<span class="fate">from “{short(run.oldest)}” to “{short(run.newest)}”</span>{/if}
    </span>
  </button>
{/snippet}

<style>
  .head button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .updating,
  .meta,
  h4,
  .ground { color: var(--text-muted); }
  h4 { margin: 0 0 6px; font-size: calc(11 * var(--px)); }
  .head { display: flex; align-items: baseline; gap: 8px; height: calc(20 * var(--px)); }
  .head h4 { min-width: 0; margin: 0; overflow: hidden; text-overflow: ellipsis; }
  .head h4, .head button, .left { white-space: nowrap; }
  .left { flex: none; color: var(--intent-warning); font-size: calc(11 * var(--px)); }
  .head button { flex: none; margin-left: auto; padding: 0 6px; font-size: calc(11 * var(--px)); }
  .columns.folded { grid-template-columns: minmax(0, 1fr); }
  .rows { margin-top: 4px; }
  .columns { display: grid; grid-template-columns: minmax(0, 1fr) 48px minmax(0, 1fr); align-items: end; }
  /* The columns differ in length, so they are read, and joined, from the top. */
  .columns > * { align-self: start; }
  svg { width: 100%; margin-top: calc(20 * var(--px) + 4px); }
  h4 { line-height: 1.4; }
  .rows { position: relative; display: grid; gap: var(--gap); }
  .drop-line { position: absolute; left: 0; right: 0; height: 2px; margin-top: -1px; background: var(--intent-info); pointer-events: none; }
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
  .commit.run { background: transparent; border-style: dashed; }
  .commit.dragged { opacity: 0.5; }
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
  .mark.passed { color: var(--intent-success); }
  .mark.failed, .mark.not-run, .mark.unclear { color: var(--intent-warning); font-weight: 600; }
  .chip { border: 1px solid var(--border-strong); border-radius: 8px; padding: 0 6px; }
  path { fill: none; stroke: var(--border-strong); stroke-width: 1.5; }
  path.conflict { stroke: var(--intent-warning); }
  path.unknown, path.updating { stroke-dasharray: 4 4; }
  path.selected { stroke: var(--intent-info); stroke-width: 2.5; }
</style>
