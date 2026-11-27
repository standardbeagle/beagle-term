<script lang="ts">
  /**
   * The quiet state for `available: false`: why there is nothing (no provider on this host, the
   * project is not indexed yet) and what to do about it. Deliberately not styled as an error — an
   * absent provider is a fact about the host, not a failure — and never raised as a toast.
   */
  import { unavailableMessage } from './code-panels';

  interface Props {
    reason?: string;
    hint?: string;
    /** The remote host's label; absent for a local session. */
    host?: string | null;
    onRetry?: () => void;
  }

  let { reason, hint, host = null, onRetry }: Props = $props();

  const message = $derived(unavailableMessage({ reason, hint }, host));
</script>

<div class="code-empty" role="status">
  <p class="title">{message.title}</p>
  {#if message.hint}
    <!-- The backend's own sentence: what to do (install a provider, wait for the index). -->
    <p class="hint">{message.hint}</p>
  {/if}
  {#if onRetry}
    <button type="button" class="retry" onclick={onRetry}>Check again</button>
  {/if}
</div>

<style>
  .code-empty {
    display: flex;
    flex-direction: column;
    gap: 6px;
    align-items: flex-start;
    padding: 12px 4px;
    color: var(--text-muted);
    font-size: 0.85rem;
  }
  .title { margin: 0; color: var(--text-primary); }
  .hint { margin: 0; line-height: 1.4; user-select: text; }
  .retry {
    font: inherit;
    font-size: 0.78rem;
    padding: 2px 10px;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: none;
    color: var(--text-muted);
    cursor: pointer;
  }
  .retry:hover { color: var(--text-primary); background: var(--bg-hover); }
</style>
