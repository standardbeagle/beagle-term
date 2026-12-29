<script lang="ts">
  /**
   * The tasks of one desktop: each is a branch in its own worktree, so an agent working in it
   * cannot write into the checkout the user is standing in. Finish removes the worktree; the
   * daemon refuses when that would lose work, and this asks the user to confirm exactly what.
   *
   * A task reads its OWN host (tasks.svelte.ts): until its owner — or a session on the same host —
   * has connected, it says which host to connect and reads nothing.
   */
  import { tick } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import {
    taskStore, hostDisplayName, workerDaemonProcessId, type Task, type TaskRefusal
  } from '$lib/stores/tasks.svelte';
  import { taskOrderStore } from '$lib/stores/task-order.svelte';
  import SortableList from './SortableList.svelte';

  interface Props {
    desktopId: string;
  }

  let { desktopId }: Props = $props();

  // The worker is a block's terminal: the desktop store knows whether it still waits for its process.
  taskStore.setWorkerStarting((id) => desktopStore.getPendingInlineSpawn(id) !== undefined);

  // The daemon's tasks, in this window's order (dragged or Alt+arrowed).
  const tasks = $derived(taskOrderStore.ordered(desktopId, taskStore.tasksFor(desktopId)));
  let refusals = $state<Record<string, TaskRefusal>>({});
  let notes = $state<Record<string, string>>({});
  let busy = $state<Record<string, boolean>>({});
  let confirmingDismiss = $state<Record<string, boolean>>({});

  function chip(task: Task): string {
    const s = task.status;
    if (!taskStore.isBound(task)) return 'not connected';
    if (s.state === 'missing') return 'worktree missing';
    if (s.state === 'unknown') return '…';
    if (s.state === 'clean') return s.unpushed > 0 ? `${s.unpushed} unpushed` : 'clean';
    return `${s.dirty + s.untracked} changed`;
  }

  /** Where the worker's process is showing now (a block or a tile), or nothing on this page. */
  function workerPane(task: Task) {
    const pid = workerDaemonProcessId(task.workerKey);
    return pid ? desktopStore.locateDaemonProcessPane(pid) : undefined;
  }

  async function openWorker(task: Task) {
    const pane = workerPane(task);
    if (!pane) return;
    planView.close();
    desktopStore.setActiveDesktop(pane.desktopId);
    desktopStore.foregroundProcess(pane.desktopId, pane.processId);
    if (!pane.executionId) return;
    await tick();
    const id = pane.executionId.replace(/["\\]/g, '\\$&');
    const header = document.querySelector<HTMLElement>(`[data-execution-id="${id}"] [data-block-header]`);
    header?.focus({ preventScroll: true });
    header?.scrollIntoView({ block: 'nearest' });
  }

  async function showDiff(task: Task) {
    busy[task.id] = true;
    try {
      const r = await taskStore.changes(task.id);
      notes[task.id] =
        r?.result === 'ok'
          ? `${r.totals.files} file(s) differ from ${task.baseRef}`
          : r?.result === 'no-merge-base'
            ? `This branch shares no history with ${task.baseRef}`
            : r?.result === 'git-failed'
              ? "Couldn't read the changes"
              : 'No diff available';
    } finally {
      busy[task.id] = false;
    }
  }

  async function finish(task: Task, acknowledge?: string[]) {
    busy[task.id] = true;
    // What an earlier press said does not stand beside this one.
    delete refusals[task.id];
    delete notes[task.id];
    try {
      const r = await taskStore.finish(task.id, { acknowledgeLoss: acknowledge });
      if ('refused' in r) {
        refusals[task.id] = r;
      } else if (!r.done) {
        notes[task.id] = r.inUse
          ? 'A program still uses the worktree folder. Close it, then press Finish again.'
          : 'Could not finish the task';
      }
    } finally {
      busy[task.id] = false;
    }
  }
</script>

<!-- Tasks sort like the docked cards: drag the card (or its handle), or Alt+Up/Down on one of its
     buttons. The order is this window's (task-order.svelte.ts); the tasks themselves are the daemon's. -->
{#if tasks.length > 0}
<SortableList
  items={tasks}
  key={(t) => t.id}
  onReorder={(ids) => taskOrderStore.reorder(desktopId, ids)}
  handleTestId="task-drag-handle"
  gap="4px"
  label="Tasks"
>
  {#snippet item(task)}
  {@const bound = taskStore.isBound(task)}
  {@const worker = workerPane(task)}
  <div class="task-card" data-testid="task-card" data-task-host={task.hostKey}>
    <div class="task-head">
      <span class="task-title" title={task.worktreePath}>{task.title}</span>
      <span class="task-chip" data-state={bound ? task.status.state : 'unbound'}>{chip(task)}</span>
    </div>
    <div class="task-branch">{task.branch} · {hostDisplayName(task)}</div>
    {#if !bound}
      <div class="task-note" data-testid="task-connect">Connect {hostDisplayName(task)} to review</div>
    {:else if notes[task.id]}
      <div class="task-note" data-testid="task-note">{notes[task.id]}</div>
    {/if}
    {#if refusals[task.id]}
      <div class="task-refusal" role="alert">
        Finishing would discard: {refusals[task.id].wouldLose.join(', ') || refusals[task.id].reason}.
        <button type="button" onclick={() => finish(task, refusals[task.id].wouldLose)}>Discard and finish</button>
        <button type="button" onclick={() => delete refusals[task.id]}>Keep</button>
      </div>
    {/if}
    {#if confirmingDismiss[task.id]}
      <div class="task-refusal" role="alert">
        The worktree and branch are left in place.
        <button type="button" onclick={() => taskStore.dismiss(task.id)}>Dismiss task</button>
        <button type="button" onclick={() => delete confirmingDismiss[task.id]}>Keep</button>
      </div>
    {/if}
    <div class="task-actions">
      <button type="button" disabled={busy[task.id] || !bound} onclick={() => showDiff(task)}>Diff</button>
      {#if worker}
        <button type="button" onclick={() => openWorker(task)}>Open worker</button>
      {/if}
      {#if !bound || task.status.state === 'missing'}
        <button type="button" onclick={() => (confirmingDismiss[task.id] = true)}>Dismiss task</button>
      {:else}
        <button type="button" disabled={busy[task.id]} onclick={() => finish(task)}>Finish</button>
      {/if}
    </div>
  </div>
  {/snippet}
</SortableList>
{/if}

<style>
  .task-card { border: 1px solid var(--border-color); border-radius: 4px; padding: 6px; font-size: calc(12 * var(--px)); }
  .task-head { display: flex; justify-content: space-between; gap: 6px; }
  .task-title { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .task-chip { font-size: calc(10 * var(--px)); opacity: 0.8; }
  .task-chip[data-state='dirty'] { color: var(--intent-warning, #d9a400); }
  .task-chip[data-state='missing'] { color: var(--intent-error, #d9534f); }
  .task-branch, .task-note { font-size: calc(10 * var(--px)); opacity: 0.65; overflow: hidden; text-overflow: ellipsis; }
  .task-refusal { font-size: calc(11 * var(--px)); margin-top: 4px; }
  .task-actions { display: flex; gap: 4px; margin-top: 4px; }
  button { font-size: calc(11 * var(--px)); cursor: pointer; }
</style>
