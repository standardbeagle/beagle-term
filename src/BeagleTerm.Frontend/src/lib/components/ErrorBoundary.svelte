<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    children: Snippet;
    fallback?: Snippet<[Error, () => void]>;
    onError?: (error: Error) => void;
  }

  let { children, fallback, onError }: Props = $props();

  function handleError(error: unknown) {
    const err = error instanceof Error ? error : new Error(String(error));
    onError?.(err);
  }
</script>

<svelte:boundary onerror={handleError}>
  {@render children()}
  {#snippet failed(error, reset)}
    {#if fallback}
      {@render fallback(error instanceof Error ? error : new Error(String(error)), reset)}
    {:else}
      <div class="error-boundary-fallback">
        <div class="error-boundary-header">
          <span class="error-boundary-icon">!</span>
          <span class="error-boundary-title">Something went wrong</span>
        </div>
        <pre class="error-boundary-message">{error instanceof Error ? error.message : String(error)}</pre>
        <button type="button" class="error-boundary-retry" onclick={reset}>Retry</button>
      </div>
    {/if}
  {/snippet}
</svelte:boundary>

<style>
  .error-boundary-fallback {
    padding: 8px 12px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.85em;
  }

  .error-boundary-header {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-bottom: 4px;
  }

  .error-boundary-icon {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 18px;
    height: 18px;
    border-radius: 50%;
    background-color: var(--intent-error);
    color: white;
    font-size: 0.75em;
    font-weight: 700;
    flex-shrink: 0;
  }

  .error-boundary-title {
    color: var(--intent-error);
    font-weight: 600;
  }

  .error-boundary-message {
    margin: 4px 0 8px;
    font-size: 0.9em;
    color: var(--fg-muted);
    white-space: pre-wrap;
    word-break: break-all;
    max-height: 80px;
    overflow-y: auto;
  }

  .error-boundary-retry {
    padding: 4px 12px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .error-boundary-retry:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }
</style>
