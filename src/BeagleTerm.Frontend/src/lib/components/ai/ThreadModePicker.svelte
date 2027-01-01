<!--
  What this chat's project does with a waiting message that looks like separate work, in the chat's header. The host
  keeps the choice and says when its judge is paused; this shows both.
-->
<script lang="ts">
  import { THREAD_MODES, type ChatJudge, type ThreadMode } from '$lib/stores/chat-queue';
  import { time } from '$lib/utils/formats.svelte';

  let { judge, onChoose }: { judge: ChatJudge; onChoose: (mode: ThreadMode) => void } = $props();

  // The host says nothing when the pause ends, so the note goes by the clock.
  let over = $state(false);
  $effect(() => {
    if (judge.restsUntil === null) return;
    const left = judge.restsUntil - Date.now();
    over = left <= 0;
    if (left <= 0) return;
    const timer = setTimeout(() => { over = true; }, left);
    return () => clearTimeout(timer);
  });
  const until = $derived(judge.mode !== 'off' && judge.restsUntil !== null && !over
    ? time(judge.restsUntil) : null);
</script>

<label class="thread-mode" title="Messages you type while Claude works, when they look like separate work. For this project.">
  <span class="thread-mode-label">Separate work</span>
  <!-- Shows what the host says: a pick is put back until its answer is here. -->
  <select value={judge.mode} data-testid="thread-mode"
    onchange={(e) => { onChoose(e.currentTarget.value as ThreadMode); e.currentTarget.value = judge.mode; }}>
    {#each THREAD_MODES as m (m.value)}
      <option value={m.value}>{m.label}</option>
    {/each}
  </select>
</label>
{#if until}
  <span class="thread-mode-paused" role="status" data-testid="thread-mode-paused"
    title="The check failed several times in a row. Your messages wait here as usual.">Check paused until {until}</span>
{/if}

<style>
  .thread-mode, .thread-mode-paused {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-muted);
  }

  .thread-mode-label {
    color: var(--text-muted);
  }

  .thread-mode select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }
</style>
