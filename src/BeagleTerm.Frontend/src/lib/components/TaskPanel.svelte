<script lang="ts">
  /**
   * The tasks of one desktop: each is a branch in its own worktree, so an agent working in it
   * cannot write into the checkout the user is standing in. Finish removes the worktree; the
   * daemon refuses when that would lose work, and this asks the user to confirm exactly what.
   */
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { taskStore, type Task, type TaskRefusal } from '$lib/stores/tasks.svelte';

  interface Props {
    desktopId: string;
  }

  let { desktopId }: Props = $props();

  // The worker is a block's terminal; ending it is the desktop store's act.
  taskStore.setWorkerStopper((id) => desktopStore.endInlinePty(id));

  const tasks = $derived(taskStore.tasksFor(desktopId));
  let refusals = $state<Record<string, TaskRefusal>>({});
  let notes = $state<Record<string, string>>({});
  let busy = $state<Record<string, boolean>>({});

  function chip(task: Task): string {
    const s = task.status;
    if (s.state === 'missing') return 'worktree missing';
    if (s.state === 'unknown') return '…';
    if (s.state === 'clean') return s.unpushed > 0 ? `${s.unpushed} unpushed` : 'clean';
    return `${s.dirty + s.untracked} changed`;
  }

  async function showDiff(task: Task) {
    busy[task.id] = true;
    try {
      const r = await taskStore.diff(task.id);
      const files = (r?.files as unknown[] | undefined)?.length;
      notes[task.id] = files === undefined ? 'No diff available' : `${files} file(s) differ from ${task.baseRef}`;
    } finally {
      busy[task.id] = false;
    }
  }

  async function finish(task: Task, acknowledge?: string[]) {
    busy[task.id] = true;
    try {
      const r = await taskStore.finish(task.id, { acknowledgeLoss: acknowledge });
      if ('refused' in r) {
        refusals[task.id] = r;
      } else if (!r.done) {
        notes[task.id] = 'Could not finish the task';
      }
    } finally {
      busy[task.id] = false;
    }
  }
</script>

{#each tasks as task (task.id)}
  <div class="task-card" data-testid="task-card">
    <div class="task-head">
      <span class="task-title" title={task.worktreePath}>{task.title}</span>
      <span class="task-chip" data-state={task.status.state}>{chip(task)}</span>
    </div>
    <div class="task-branch">{task.branch}</div>
    {#if notes[task.id]}<div class="task-note">{notes[task.id]}</div>{/if}
    {#if refusals[task.id]}
      <div class="task-refusal" role="alert">
        Finishing would discard: {refusals[task.id].wouldLose.join(', ') || refusals[task.id].reason}.
        <button type="button" onclick={() => finish(task, refusals[task.id].wouldLose)}>Discard and finish</button>
        <button type="button" onclick={() => delete refusals[task.id]}>Keep</button>
      </div>
    {/if}
    <div class="task-actions">
      <button type="button" disabled={busy[task.id]} onclick={() => showDiff(task)}>Diff</button>
      {#if task.status.state === 'missing'}
        <button type="button" onclick={() => taskStore.dismiss(task.id)}>Dismiss</button>
      {:else}
        <button type="button" disabled={busy[task.id]} onclick={() => finish(task)}>Finish</button>
      {/if}
    </div>
  </div>
{/each}

<style>
  .task-card { border: 1px solid var(--border-color); border-radius: 4px; padding: 6px; font-size: 12px; }
  .task-head { display: flex; justify-content: space-between; gap: 6px; }
  .task-title { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .task-chip { font-size: 10px; opacity: 0.8; }
  .task-chip[data-state='dirty'] { color: var(--warning-color, #d9a400); }
  .task-chip[data-state='missing'] { color: var(--error-color, #d9534f); }
  .task-branch, .task-note { font-size: 10px; opacity: 0.65; overflow: hidden; text-overflow: ellipsis; }
  .task-refusal { font-size: 11px; margin-top: 4px; }
  .task-actions { display: flex; gap: 4px; margin-top: 4px; }
  button { font-size: 11px; cursor: pointer; }
</style>
