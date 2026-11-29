<script lang="ts">
  /**
   * One part of the window whose render failure stays its own.
   *
   * Svelte runs every effect in one flush, and an effect that throws with no `<svelte:boundary>`
   * above it is rethrown out of that flush: the effects queued after it in the same pass do not run,
   * and the `flushSync()` that started the pass throws to its caller. In this app the callers are
   * the stores' WebSocket handlers and reply continuations (flush-sync rule), so one broken effect
   * in, say, the rail turned every later store write into an exception in whatever code made it —
   * a reconnect's `sm:connected` continuation died before it asked for its tab's session, while
   * the window went on taking clicks and drawing nothing. A boundary catches the error where it
   * happened instead: this region shows that it failed and offers Retry, the flush goes on, and the
   * error is written to the GUI's debug log (`render` → `diag:clientError`).
   */
  import type { Snippet } from 'svelte';
  import { recordDiagnostic } from '$lib/utils/client-diagnostics';

  interface Props {
    /** What this region is, for the log line and the notice ("rail", "dock", "status bar"). */
    name: string;
    children: Snippet;
  }

  let { name, children }: Props = $props();

  function handleError(error: unknown) {
    recordDiagnostic('render', `[${name}]`, error);
  }
</script>

<svelte:boundary onerror={handleError}>
  {@render children()}
  {#snippet failed(error, reset)}
    <div class="region-failed" role="alert" data-testid="region-failed" data-region={name}>
      <span class="title">The {name} failed to draw.</span>
      <span class="message" title={error instanceof Error ? error.message : String(error)}>
        {error instanceof Error ? error.message : String(error)}
      </span>
      <button type="button" onclick={reset}>Retry</button>
    </div>
  {/snippet}
</svelte:boundary>

<style>
  .region-failed {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    padding: 6px 10px;
    border: 1px solid var(--intent-error);
    border-radius: 4px;
    background-color: color-mix(in srgb, var(--intent-error) 8%, var(--bg-primary));
    font-size: 0.85em;
  }

  .title {
    color: var(--intent-error);
    font-weight: 600;
    white-space: nowrap;
  }

  .message {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-muted);
  }

  button {
    padding: 2px 10px;
    background-color: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    cursor: pointer;
  }
</style>
