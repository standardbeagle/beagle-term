<script lang="ts">
  /** The tasks of one project or of all: what holds up the most, then the picture or the list of them, grouped and searched. */
  import type { Snippet } from 'svelte';
  import { SvelteSet } from 'svelte/reactivity';
  import { taskGraphStore } from '$lib/stores/task-graph.svelte';
  import { taskView, type TaskLook } from '$lib/stores/task-view.svelte';
  import { GROUP_NAMES, STATE_NAMES, groupTasks, isHit, type GroupBy, type TaskGroup, type TaskNode } from '$lib/utils/task-graph';
  import { place, type Placement } from '$lib/utils/task-graph-layout';
  import { hostInText, hostLabelOf } from '$lib/utils/host-name';
  import { plural } from '$lib/utils/plan-words';
  import PlanSwitch from '../PlanSwitch.svelte';
  import TaskList from './TaskList.svelte';
  import TaskMark from './TaskMark.svelte';
  import TaskPicture from './TaskPicture.svelte';

  interface Props {
    /** The window's key of the only project wanted; null: all of them. */
    project: string | null;
    now: number;
    /** The id of the task whose detail is open. */
    picked: string | null;
    onPick: (t: TaskNode) => void;
    /** The line of work in its order, where the page has it. */
    line?: Snippet;
  }
  let { project, now, picked, onPick, line }: Props = $props();

  const ofAll = $derived(project === null);
  $effect(() => taskGraphStore.start());
  const picture = $derived(taskGraphStore.picture(project));
  let prior: Placement | null = null;
  const placement = $derived((prior = place(prior, picture.tasks, picture.links)));

  const by = $derived(taskView.groupBy(ofAll));
  const choices = $derived((Object.keys(GROUP_NAMES) as GroupBy[]).filter((g) => g !== (ofAll ? 'none' : 'project')));
  let width = $state(0);
  const isNarrow = $derived(width > 0 && width <= 700);
  /** A host without the picture's facts still has its line of work. */
  const chosen = $derived(taskView.look ?? (taskGraphStore.loaded && picture.tasks.length === 0 && line ? 'line' : null));
  const look = $derived<TaskLook>(chosen === 'line' ? (line ? 'line' : 'picture') : isNarrow ? 'list' : (chosen ?? 'picture'));
  const looks = $derived<Array<{ id: TaskLook; name: string }>>([
    ...(isNarrow ? [] : [{ id: 'picture' as const, name: 'Picture' }]), { id: 'list', name: 'List' }, ...(line ? [{ id: 'line' as const, name: 'Backlog' }] : [])
  ]);

  let search = $state('');
  const groups = $derived(groupTasks(picture.tasks, by, (t) => placement.open.has(t.key)));
  const unfolded = new SvelteSet<string>();
  const foldOf = (g: TaskGroup) => `${by} ${g.key}`;
  const isUnfolded = (g: TaskGroup) => unfolded.has(foldOf(g));
  const onFold = (g: TaskGroup) => { if (!unfolded.delete(foldOf(g))) unfolded.add(foldOf(g)); };
  const hits = (t: TaskNode) => isHit(t, search.trim());
  /** A search looks among the finished ones too. */
  const finishedOf = (g: TaskGroup) => (search.trim() ? g.finished.filter(hits) : isUnfolded(g) ? g.finished : []);

  const root = $derived(picture.chain && picture.tasks.find((t) => t.key === picture.chain!.keys[0]));
  const states = $derived(Object.keys(STATE_NAMES).filter((s) => s !== 'finished' && picture.tasks.some((t) => t.state === s)));
  const kinds = $derived(new Set(picture.links.filter((l) => l.open).map((l) => l.kind)));
  const shared = $derived({ ofProjects: by === 'project', picture, groups, now, picked, isHit: hits, finishedOf, isUnfolded, onFold, onPick });
</script>

<div class="tasks" data-testid="tasks" data-look={look} bind:clientWidth={width}>
  <div class="tools">
    {#if looks.length > 1}<PlanSwitch label="How the tasks are shown" options={looks} value={look} onPick={(to) => { taskView.look = to; }} />{/if}
    {#if look !== 'line'}
      <input type="search" placeholder="Find a task" aria-label="Find a task" data-testid="task-search" bind:value={search} />
      <label>Group by
        <select class="plan-btn" data-testid="task-group-by" value={by} onchange={(e) => taskView.setGroupBy(ofAll, e.currentTarget.value as GroupBy)}>
          {#each choices as g (g)}<option value={g}>{GROUP_NAMES[g]}</option>{/each}
        </select>
      </label>
      {#if look === 'picture'}
        <ul class="key" aria-label="What the signs mean">
          {#each states as s (s)}<li><TaskMark state={s} size={13} named={false} />{STATE_NAMES[s]}</li>{/each}
          {#if kinds.has('result')}<li><svg width="30" height="8" aria-hidden="true"><path d="M0 4h23" /><path class="tip" d="M22 0l8 4-8 4z" /></svg>needs its result</li>{/if}
          {#if kinds.has('files')}<li><svg class="files" width="32" height="8" aria-hidden="true"><path d="M0 4h24" /><circle cx="28" cy="4" r="2.6" /></svg>changes the same files</li>{/if}
        </ul>
      {/if}
    {/if}
  </div>
  {#if look === 'line'}<div class="line">{@render line?.()}</div>
  {:else}
    {#if root && picture.chain}
      <p class="hold" data-testid="tasks-hold"><b>Holds up the most:</b> <button type="button" class="plan-link" onclick={() => onPick(root)}>{root.title}</button>
        <span>{plural(picture.chain.holds, 'task waits', 'tasks wait')} for it, {plural(picture.chain.keys.length - 1, 'step', 'steps')} deep</span></p>
    {/if}
    {#if taskGraphStore.error}<p class="plan-caution note" role="status">The tasks could not be read{taskGraphStore.loaded ? ' again' : ''}: {taskGraphStore.error}</p>{/if}
    {#each taskGraphStore.silent as h (h.hostKey)}<p class="plan-caution note" data-testid="tasks-silent">The tasks of {hostInText(hostLabelOf(h.hostKey, h.hostLabel))} are {h.older ? 'not shown: it' : 'as they were last known: it'} {h.text}.</p>{/each}
    {#if picture.tasks.length === 0}
      {#if taskGraphStore.loaded}<p class="none" data-testid="tasks-none">No task is in the backlog{ofAll ? '' : ' of this project'}.</p>
      {:else if !taskGraphStore.error}<p class="none" role="status">Reading the tasks</p>{/if}
    {:else if look === 'list'}<TaskList {...shared} />
    {:else}<TaskPicture {...shared} {placement} />{/if}
  {/if}
</div>

<style>
  .tasks { flex: 1; min-height: 0; display: flex; flex-direction: column; }
  .tools { flex: none; display: flex; flex-wrap: wrap; align-items: center; gap: 7px 12px; padding: 9px 18px; }
  input { width: 13em; min-height: 28px; padding: 4px 9px; border: 1px solid var(--border-strong); border-radius: 6px; background: var(--surface-base); color: inherit; font: inherit; }
  label { color: var(--text-muted); }
  select { background: var(--surface-base); color: var(--text-primary); }
  .key { display: flex; flex-wrap: wrap; gap: 3px 14px; margin: 0; padding: 0; list-style: none; font-size: 0.86em; color: var(--text-muted); }
  .key li { display: inline-flex; align-items: center; gap: 5px; white-space: nowrap; }
  .key > li > svg path { stroke: var(--text-primary); stroke-width: 2; }
  .key .tip { fill: var(--text-primary); stroke: none; }
  .key .files path { stroke: var(--plan-reserved); stroke-width: 1.6; stroke-dasharray: 5 4; }
  .key .files circle { fill: none; stroke: var(--plan-reserved); stroke-width: 1.5; }
  .hold { flex: none; display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 10px; margin: 0 18px 8px; padding: 6px 11px; border-radius: 6px; background: color-mix(in srgb, var(--plan-trouble) 15%, var(--surface-base)); }
  .hold b { color: var(--tx-trouble); }
  .hold span { font-size: 0.9em; color: color-mix(in srgb, var(--text-primary) 82%, var(--surface-base)); }
  p.plan-caution.note { margin: 0 18px 8px; }
  .none { margin: 6px 18px; color: var(--text-muted); }
  .line { flex: 1; min-height: 0; overflow: auto; padding: 4px 18px 24px; }

  .tasks:not([data-look='line']) > :global(:last-child) { border-top: 1px solid var(--border); }
  @container plan (max-width: 700px) {
    .tools { padding: 8px 12px; }
    input { flex: 1 1 100%; width: auto; }
    .hold { margin-inline: 12px; }
  }
  :global([data-input-mode='touch']) input { min-height: 44px; }
</style>
