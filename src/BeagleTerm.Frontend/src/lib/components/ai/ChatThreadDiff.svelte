<!--
  A thread's changes, read by the host's daemon when the user asks (`process:thread-diff`): everything its folder has
  that the commit it started from had not. Read-only.
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { getDiffLineClass } from '$lib/components/widgets/git-status';
  import { chipLabel, readThreadDiff, type ChatQueueTarget, type ChatThreadRow, type ThreadDiff } from '$lib/stores/chat-queue';

  interface Props {
    target: ChatQueueTarget;
    thread: ChatThreadRow;
    onClose: () => void;
  }

  let { target, thread, onClose }: Props = $props();

  let diff = $state<ThreadDiff | null>(null);
  let error = $state<string | null>(null);
  let dialog: HTMLDivElement;

  onMount(() => {
    let alive = true;
    void readThreadDiff(target, thread.id).then((got) => {
      if (!alive) return;
      if (got.ok) diff = got.value;
      else error = got.error.message;
    });
    dialog?.focus();
    return () => { alive = false; };
  });

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      e.stopPropagation();
      onClose();
    }
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<div class="backdrop" role="presentation" onclick={onClose}>
  <!-- svelte-ignore a11y_click_events_have_key_events -->
  <div class="dialog" role="dialog" aria-modal="true" aria-label="Changes of the thread" tabindex="-1" bind:this={dialog}
    data-testid="chat-thread-diff" onclick={(e) => e.stopPropagation()} onkeydown={onKey}>
    <header>
      <div class="titles">
        <strong>{chipLabel(thread.text)}</strong>
        <span class="branch">Branch {thread.branch}, not merged</span>
      </div>
      <button data-panel-close type="button" class="close" aria-label="Close" onclick={onClose}>×</button>
    </header>
    {#if error}
      <p class="error" role="alert">{error}</p>
    {:else if !diff}
      <p class="muted" role="status">Reading the changes…</p>
    {:else}
      {#if diff.truncated}<p class="muted">Too long to show whole. The rest is on the branch.</p>{/if}
      {#if diff.diff}
        <pre class="body">{#each diff.diff.split('\n') as line, index (index)}<span class={getDiffLineClass(line)}>{line}
</span>{/each}</pre>
      {:else}
        <p class="muted">No changes.</p>
      {/if}
    {/if}
  </div>
</div>

<style>
  .backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center;
    background: color-mix(in srgb, var(--bg-primary, #000) 55%, transparent); }
  .dialog { width: min(1000px, 92vw); max-height: 86vh; display: flex; flex-direction: column; background: var(--bg-secondary, var(--bg-primary));
    border: 1px solid var(--border); border-radius: 6px; outline: none; overflow: hidden; }
  header { display: flex; align-items: center; gap: 0.75rem; padding: 0.5rem 0.75rem; border-bottom: 1px solid var(--border); }
  .titles { display: flex; flex-direction: column; min-width: 0; flex: 1; }
  .branch { font-size: 0.85em; color: var(--text-muted); }
  .close { background: transparent; border: none; color: inherit; cursor: pointer; font-size: 1.25rem; line-height: 1; }
  .body { margin: 0; padding: 0.5rem 0.75rem; overflow: auto; font-size: calc(13 * var(--px)); white-space: pre-wrap; word-break: break-all; }
  .diff-add { color: var(--tx-done); background-color: color-mix(in srgb, var(--accent-green) 10%, transparent); }
  .diff-del { color: var(--tx-error); background-color: color-mix(in srgb, var(--accent-red) 10%, transparent); }
  .diff-ctx { color: var(--fg-muted); }
  .error, .muted { margin: 0.5rem 0.75rem; }
  .muted { color: var(--text-muted); }
  .error { color: var(--tx-error); }
</style>
