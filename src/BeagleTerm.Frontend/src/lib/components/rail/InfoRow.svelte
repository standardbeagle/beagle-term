<script lang="ts">
  /** An info line under a project in the Projects lens (ProjectsLens): one of its runs, or a piece of work that waits in its backlog. */
  import When from '../When.svelte';
  import WorkMark from '../plan/WorkMark.svelte';
  import RailIcon from './rail-icons.svelte';
  import { partOf } from '$lib/utils/work-list';
  import type { ProjectRow } from './project-rows';
  import { runName, runText, shortAgo } from './run-line-words';

  interface Props {
    row: Extract<ProjectRow, { kind: 'run' | 'work' }>;
    /** Its place among its project's rows. */
    pos: number;
    size: number;
    /** It is the tree's one tab stop. */
    tabStop: boolean;
    now: number;
    onkeydown: (e: KeyboardEvent) => void;
    onfocus: () => void;
    onactivate: () => void;
    onmenu: (x: number, y: number) => void;
  }

  let { row, pos, size, tabStop, now, onkeydown, onfocus, onactivate, onmenu }: Props = $props();
</script>

{#if row.kind === 'run'}
  {@const r = row.run}
  <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
  <div
    class="run"
    class:failed={r.state === 'failed' && r.alerts}
    class:finding={r.state === 'failed' && !r.alerts}
    class:live={r.state === 'running' || r.state === 'waiting'}
    role="treeitem"
    aria-level={2}
    aria-posinset={pos}
    aria-setsize={size}
    aria-selected={false}
    aria-label={runName(row, now)}
    tabindex={tabStop ? 0 : -1}
    data-prow={row.key}
    data-kind="run"
    data-state={r.state}
    data-testid="project-run"
    title={`${r.kind} ${r.name}: ${r.detail}`}
    {onkeydown}
    {onfocus}
    onclick={onactivate}
    oncontextmenu={(e) => { e.preventDefault(); onmenu(e.clientX, e.clientY); }}
  >
    <span class="rk" aria-hidden="true"><RailIcon name={r.kind} size={11} /></span>
    <span class="rn">{r.name}</span>
    <span class="rs">{runText(r)}</span>
    <span class="ra" aria-hidden="true"><When at={r.endedAt ?? r.startedAt}>{shortAgo(r.endedAt ?? r.startedAt, now)}</When></span>
  </div>
  {#if row.last && row.group.moreRuns > 0}
    <div class="run-more" aria-hidden="true">+{row.group.moreRuns} more</div>
  {/if}
{:else}
  {@const w = row.work}
  <!-- svelte-ignore a11y_click_events_have_key_events (keys on keydown) -->
  <div
    class="run"
    role="treeitem"
    aria-level={2}
    aria-posinset={pos}
    aria-setsize={size}
    aria-selected={false}
    aria-label={w ? `${w.item.title}, ${w.item.state === 'ready' ? 'ready to run' : w.item.state === 'queued' ? 'in line' : 'entered'}. Enter opens it.` : `${row.more} more in the backlog. Enter opens the project.`}
    tabindex={tabStop ? 0 : -1}
    data-prow={row.key}
    data-kind="work"
    data-state={w?.item.state}
    data-testid="project-work"
    title={w?.item.title}
    {onkeydown}
    {onfocus}
    onclick={onactivate}
  >
    <span class="rk" aria-hidden="true">{#if w}<WorkMark part={partOf(w.item)} />{/if}</span>
    <span class="rn">{w ? w.item.title : `${row.more} more in the backlog`}</span>
  </div>
{/if}

<style>
  /* An info line: one line, quieter than a leaf. Name elides first; state and age never do. */
  .run {
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 20px;
    margin: 0 6px 0 0;
    padding: 1px 6px 1px 18px;
    border-radius: 4px;
    font-size: var(--fs-meta);
    line-height: 1.3;
    color: var(--text-muted);
    cursor: pointer;
    outline: none;
  }

  .run:hover {
    background: var(--rail-hover);
    color: var(--text-primary);
  }

  .run:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .rk {
    flex: none;
    display: grid;
    place-items: center;
    width: 12px;
  }

  .rn {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .rs {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .run.failed .rs,
  .run.failed .rk {
    color: var(--tx-error);
  }

  /* A verdict (failing tests): informative, never the error colour. */
  .run.finding .rs {
    color: var(--intent-info);
  }

  .run.live .rs {
    color: var(--text-primary);
  }

  .ra {
    flex: none;
    font-variant-numeric: tabular-nums;
  }

  .run-more {
    padding: 0 6px 2px 36px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }
</style>
