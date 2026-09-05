<script lang="ts">
  /**
   * What to do when restore did not finish.
   *
   * Two surfaces, one component, because they are the same sentence at two scales. If the layout
   * itself never arrived there are no tabs to hang anything on — the window is blank, the status
   * bar says *connected* because the link is fine, and before this there was no message and no
   * retry at all. If the layout arrived but a liveness list did not, the records were KEPT
   * (contract C2) and this is what says so and offers another attempt.
   *
   * Deliberately not a toast: a toast for the blank-window case disappears, and what is left
   * behind is a blank window.
   */
  import { restoreStatus } from '$lib/stores/restore-status.svelte';

  const failures = $derived(restoreStatus.verifyFailures);
</script>

{#if restoreStatus.isBootstrapFailed}
  <div class="restore-panel" role="alert" data-testid="restore-failed">
    <h2>Could not load your desktops</h2>
    <p class="detail">{restoreStatus.error ?? 'The backend did not answer.'}</p>
    <p class="hint">
      Your desktops and their sessions are safe — this window could not read them. Nothing has
      been deleted.
    </p>
    <button type="button" class="primary" data-testid="restore-retry" onclick={() => restoreStatus.retry()}>
      Retry
    </button>
  </div>
{:else if restoreStatus.phase === 'loading' && restoreStatus.attempt > 1}
  <div class="restore-panel" data-testid="restore-retrying">
    <p class="detail">
      Loading your desktops — attempt {restoreStatus.attempt}…
    </p>
  </div>
{/if}

{#if failures.length > 0}
  <div class="verify-failures" data-testid="verify-failures">
    {#each failures as failure (failure.id)}
      <div class="verify-failure" role="status">
        <span class="text">
          Could not check whether this desktop's {failure.what} are still running
          ({failure.message}). They have been kept.
        </span>
        <span class="actions">
          <button type="button" onclick={() => restoreStatus.retryVerify(failure.id)}>Retry</button>
          <button type="button" onclick={() => restoreStatus.dismissVerifyFailure(failure.id)}>
            Dismiss
          </button>
        </span>
      </div>
    {/each}
  </div>
{/if}

<style>
  .restore-panel {
    margin: var(--spacing-lg) auto;
    max-width: 42rem;
    padding: var(--spacing-md);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    text-align: center;
  }

  .restore-panel h2 {
    margin: 0 0 var(--spacing-xs);
    font-size: 1.1em;
  }

  .detail {
    color: var(--text-secondary);
    margin: 0 0 var(--spacing-xs);
  }

  .hint {
    color: var(--text-secondary);
    font-size: 0.9em;
    margin: 0 0 var(--spacing-sm);
  }

  .primary {
    background: var(--accent-color, var(--bg-tertiary));
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 4px 16px;
    cursor: pointer;
    font: inherit;
  }

  .verify-failures {
    display: flex;
    flex-direction: column;
    gap: var(--spacing-xs);
    margin: var(--spacing-xs);
  }

  .verify-failure {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--spacing-sm);
    flex-wrap: wrap;
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-tertiary);
    font-size: 0.85em;
  }

  .actions {
    display: flex;
    gap: var(--spacing-xs);
  }

  .actions button {
    background: var(--bg-secondary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 10px;
    cursor: pointer;
    font: inherit;
  }
</style>
