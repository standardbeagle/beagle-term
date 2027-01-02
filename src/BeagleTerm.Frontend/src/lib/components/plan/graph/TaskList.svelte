<script lang="ts">
  /** The same tasks and groups as the picture, as a list: for a narrow page, and for whom a picture of lines says nothing. */
  import { countsOf, waitWords, type TaskGroup, type TaskNode, type TaskPicture } from '$lib/utils/task-graph';
  import { capitalized } from '$lib/utils/plan-words';
  import FinishedFold from './FinishedFold.svelte';
  import GroupName from './GroupName.svelte';
  import TaskRow from './TaskRow.svelte';

  interface Props {
    picture: TaskPicture;
    groups: TaskGroup[];
    ofProjects: boolean;
    now: number;
    picked: string | null;
    isHit: (t: TaskNode) => boolean;
    finishedOf: (g: TaskGroup) => TaskNode[];
    isUnfolded: (g: TaskGroup) => boolean;
    onFold: (g: TaskGroup) => void;
    onPick: (t: TaskNode) => void;
  }
  let { picture, groups, ofProjects, now, picked, isHit, finishedOf, isUnfolded, onFold, onPick }: Props = $props();
  const lineOf = (t: TaskNode) => { const w = t.state === 'waits' ? waitWords(t, picture) : []; return w.length > 0 ? capitalized(w.join(', and ')) : undefined; };
</script>

<div class="list" data-testid="task-list">
  {#each groups as g (g.key)}
    {@const open = g.open.filter(isHit)}
    {@const finished = finishedOf(g)}
    {#if open.length > 0 || g.finished.length > 0}
      <section aria-label={g.key || 'Tasks'} data-testid="task-group" data-group={g.key}>
        <h3><GroupName group={g} {ofProjects} fallback="Open tasks" /> <span>{countsOf(g.open)}</span></h3>
        {#each open as t (t.key)}<TaskRow task={t} {now} picked={picked === t.id} {onPick} line={lineOf(t)} />{/each}
        <FinishedFold group={g} unfolded={isUnfolded(g)} {onFold} />
        {#each finished as t (t.key)}<TaskRow task={t} {now} picked={picked === t.id} {onPick} />{/each}
      </section>
    {/if}
  {/each}
</div>

<style>
  .list { flex: 1; min-height: 0; overflow: auto; padding: 2px 18px 18px; }
  section { padding: 10px 0 4px; max-width: 90ch; }
  h3 { margin: 0 0 4px; font-size: 1em; font-weight: 650; overflow-wrap: anywhere; }
  h3 span { margin-left: 6px; font-size: 0.88em; font-weight: 400; color: var(--text-muted); }
</style>
