<script lang="ts">
  /** What a program says it is working on, a line a task, on its docked card. */
  import { stateLabel, type ProgramStatusState, type taskLines } from '$lib/terminal/program-status';

  /** A task line's mark, by its record's state (read out as `stateLabel`). */
  const TASK_MARK: Record<ProgramStatusState, string> = { working: '●', blocked: '!', done: '✓', error: '✗', idle: '○' };

  let { tasks, label }: { tasks: ReturnType<typeof taskLines>; label: string } = $props();
</script>

<!-- The program's child status records (OSC 7501 ids): one line each, its state as a mark. Untrusted text. -->
<ul class="dock-tasks" data-testid="dock-tasks" aria-label={label}>
  {#each tasks.lines as t (t.key)}
    <li class="dock-task-line" data-state={t.record.state} data-testid="dock-task" style:padding-left={`${(t.depth - 1) * 8}px`}>
      <span class="dock-task-mark" aria-hidden="true">{TASK_MARK[t.record.state]}</span>
      <span class="dock-task-label" title={t.record.app ? `${t.label} (${t.record.app})` : t.label}>{t.label}</span>
      <span class="sr-only">{stateLabel(t.record)}</span>
      {#if t.record.state === 'working' && t.record.progress !== undefined}
        <span class="dock-task-pct" aria-hidden="true">{t.record.progress}%</span>
      {/if}
      {#if t.detail}<span class="dock-task-detail" title={t.detail}>{t.detail}</span>{/if}
    </li>
  {/each}
  {#if tasks.more > 0}
    <li class="dock-task-more" data-testid="dock-task-more">+{tasks.more} more</li>
  {/if}
</ul>

<style>
  .dock-tasks {
    flex: 1 1 100%;
    min-width: 0;
    margin: 0;
    padding: 0 2px;
    list-style: none;
    font-size: 11px;
    line-height: 1.35;
  }

  .dock-task-line {
    display: flex;
    gap: 4px;
    min-width: 0;
    white-space: nowrap;
  }

  .dock-task-mark {
    flex: none;
    width: 1em;
    text-align: center;
  }

  .dock-task-line[data-state='blocked'] .dock-task-mark {
    color: var(--accent-yellow, inherit);
  }

  .dock-task-line[data-state='error'] .dock-task-mark {
    color: var(--accent-red, inherit);
  }

  .dock-task-line[data-state='done'] .dock-task-mark {
    color: var(--accent-green, inherit);
  }

  .dock-task-label {
    flex: none;
    max-width: 50%;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dock-task-pct,
  .dock-task-detail,
  .dock-task-more {
    opacity: 0.7;
  }

  .dock-task-detail {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    padding: 0;
    margin: -1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
    border: 0;
  }
</style>
