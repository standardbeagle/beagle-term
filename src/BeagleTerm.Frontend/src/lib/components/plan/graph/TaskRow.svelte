<script lang="ts">
  /** A task as a line of a list: its state, its title and where it stands. */
  import { taskLine, type TaskNode } from '$lib/utils/task-graph';
  import TaskMark from './TaskMark.svelte';

  interface Props { task: TaskNode; now: number; picked: boolean; onPick: (t: TaskNode) => void; /** In place of where it stands. */ line?: string }
  let { task, now, picked, onPick, line }: Props = $props();
</script>

<button type="button" class="plan-row task" aria-current={picked ? 'true' : undefined} data-testid="task-row" data-task={task.id} data-state={task.state} onclick={() => onPick(task)}>
  <TaskMark state={task.state} />
  <span class="tx"><span class="title">{task.title}</span><small>{line ?? taskLine(task, now)}</small></span>
</button>

<style>
  .task { display: grid; grid-template-columns: 18px minmax(0, 1fr); gap: 0 8px; align-items: start; padding: 6px 4px; border-top: 1px solid var(--border); border-radius: 0; }
  .task > :global(svg) { margin-top: 2px; }
  .tx { min-width: 0; }
  .title { display: block; overflow-wrap: anywhere; line-height: 1.3; }
  small { display: block; font-size: 0.86em; color: var(--text-muted); overflow-wrap: anywhere; }
</style>
