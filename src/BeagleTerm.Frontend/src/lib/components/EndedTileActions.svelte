<script lang="ts">
  /**
   * What is left to do with an exited terminal tile, on its own header and its row in the rail:
   * Resume its conversation in place (process-resume-action.ts) when it said which one, and Dismiss
   * it (process-clear.ts — removes the tile and its layout row, never a stop). Neither is offered
   * for anything still running; a dead tile gets no drag or split either (ExecutionBlock).
   */
  import { clearActionFor } from '$lib/stores/process-clear';
  import { resumeActionFor } from '$lib/stores/process-resume-action';

  interface Props {
    desktopId: string;
    processId: string;
    /** The rail's row: smaller, and a press on it must not activate or drag the row. */
    compact?: boolean;
  }

  let { desktopId, processId, compact = false }: Props = $props();

  const dismiss = $derived.by(() => {
    const act = clearActionFor(desktopId, processId);
    return act?.removesProcess ? act : null;
  });
  const resume = $derived(dismiss ? resumeActionFor(desktopId, processId) : null);

  function hold(e: Event) {
    e.stopPropagation();
  }
</script>

{#if dismiss}
  <span class="ended-actions" class:compact data-testid="ended-tile-actions">
    {#if resume}
      <button type="button" class="resume" data-testid="ended-tile-resume" title={resume.title}
        onpointerdown={hold}
        onclick={(e) => { e.stopPropagation(); resumeActionFor(desktopId, processId)?.run(); }}>{resume.label}</button>
    {/if}
    <button type="button" class="dismiss" data-testid="ended-tile-dismiss" title={dismiss.label} aria-label="Dismiss"
      onpointerdown={hold}
      onclick={(e) => { e.stopPropagation(); clearActionFor(desktopId, processId)?.run(); }}>
      <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true" focusable="false">
        <path d="M4 4l8 8M12 4l-8 8" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
      </svg>
    </button>
  </span>
{/if}

<style>
  .ended-actions {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    flex-shrink: 0;
  }

  button {
    display: inline-flex;
    align-items: center;
    background: none;
    border: 1px solid transparent;
    border-radius: 3px;
    color: inherit;
    font: inherit;
    cursor: pointer;
    padding: 1px 6px;
  }

  .resume {
    border-color: var(--border-color);
  }

  .compact button {
    padding: 0 4px;
    font-size: 0.85em;
  }

  .resume:hover,
  .resume:focus-visible {
    border-color: var(--accent, var(--border-color));
    color: var(--accent, inherit);
  }

  .dismiss:hover,
  .dismiss:focus-visible {
    border-color: var(--border-color);
    color: var(--intent-error);
  }
</style>
