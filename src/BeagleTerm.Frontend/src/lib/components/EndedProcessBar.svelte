<script lang="ts">
  /**
   * Across the top of the pane of a process that is already gone — exited, or a tile whose session
   * a daemon restart took — with the one thing left to do with it: close it (process-clear.ts, never
   * a stop). The taskbar's × is not enough on its own: the taskbar is hidden on a desktop with a
   * single process, which is exactly where a dead one used to be impossible to remove.
   */
  import { processTitle } from '$lib/stores/process-title';
  import type { DesktopProcess } from '$lib/types/desktop';
  import type { ClearAction } from '$lib/stores/process-clear';
  import type { ResumeAction } from '$lib/stores/process-resume-action';

  interface Props {
    process: DesktopProcess;
    action: ClearAction;
    /** Its conversation can be resumed in place (process-resume-action.ts). */
    resume?: ResumeAction | null;
  }

  let { process, action, resume = null }: Props = $props();

  const what = $derived(
    process.state === 'exited'
      ? `exited${process.exitCode !== undefined && process.exitCode !== null ? ` with code ${process.exitCode}` : ''}`
      // Its own panel says how a chat's agent ended.
      : process.type === 'agent' ? 'has no agent running' : 'lost its session when the session daemon restarted'
  );
</script>

<div class="ended-bar" data-testid="ended-process-bar" role="status">
  <span class="label"><span class="name">{processTitle(process)}</span> {what}</span>
  {#if resume}
    <button type="button" class="close-btn resume-btn" data-testid="ended-process-resume" title={resume.title} onclick={resume.run}>
      {resume.label}
    </button>
  {/if}
  <button data-panel-close type="button" class="close-btn" class:after-resume={!!resume} data-testid="ended-process-close" title={action.label} onclick={action.run}>
    Close
  </button>
</div>

<style>
  .ended-bar {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 4px 12px;
    background: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.85);
  }

  .name {
    color: var(--fg-primary);
    font-weight: 500;
  }

  .close-btn {
    margin-left: auto;
    padding: 2px 10px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    font: inherit;
    cursor: pointer;
  }

  .close-btn.after-resume {
    margin-left: 0;
  }

  .resume-btn:hover,
  .resume-btn:focus-visible {
    border-color: var(--accent, var(--border-color));
    color: var(--accent, var(--fg-primary));
  }

  .close-btn:not(.resume-btn):hover,
  .close-btn:not(.resume-btn):focus-visible {
    border-color: var(--intent-error);
    color: var(--intent-error);
  }
</style>
