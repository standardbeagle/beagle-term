<script lang="ts">
  /** The model, effort and permission mode of a `/claude` chat, as its CLI offers and reports them. */
  import type { ClaudeControls } from '$lib/stores/claude-controls.svelte';

  let { controls }: { controls: ClaudeControls } = $props();
</script>

<!--
  Each picker shows what the state says, and its change handler puts it back to that: a pick
  the CLI refuses (or one that could not be sent) leaves the state where it was, and Svelte
  does not rewrite a select whose bound value did not change. The model shows the model the
  CLI RUNS, so it moves when the CLI confirms the change, not when it is picked.
-->
{#if controls.offered}
  {#if controls.offered.models.length}
    <label class="claude-config" title={controls.modelChoice?.description ?? 'Model'}>
      <span class="claude-config-label">Model</span>
      <select value={controls.modelChoice?.value ?? ''} disabled={!controls.enabled}
        onchange={(e) => { controls.chooseModel(e.currentTarget.value); e.currentTarget.value = controls.modelChoice?.value ?? ''; }}>
        {#if !controls.modelChoice}<option value="">{controls.modelLabel}</option>{/if}
        {#each controls.offered.models as m (m.value)}
          <option value={m.value}>{m.displayName}</option>
        {/each}
      </select>
      {#if controls.answering}
        <span data-testid="claude-answering" title="Claude answered with another model than the one chosen here, as it does in plan mode or when one is overloaded">{controls.answering} answers</span>
      {/if}
    </label>
  {/if}
  {#if controls.modelChoice?.effortLevels.length}
    <label class="claude-config" title="Effort: how much the model thinks before it answers">
      <span class="claude-config-label">Effort</span>
      <select value={controls.effort ?? ''} disabled={!controls.enabled}
        onchange={(e) => { controls.chooseEffort(e.currentTarget.value); e.currentTarget.value = controls.effort ?? ''; }}>
        <option value="">default</option>
        {#if controls.effort && !controls.modelChoice.effortLevels.includes(controls.effort)}<option value={controls.effort}>{controls.effort}</option>{/if}
        {#each controls.modelChoice.effortLevels as level (level)}
          <option value={level}>{level}</option>
        {/each}
      </select>
    </label>
  {/if}
  <label class="claude-config" title="Which tool uses Claude asks you about">
    <span class="claude-config-label">Permissions</span>
    <select value={controls.cliPermissionMode ?? 'default'} disabled={!controls.enabled}
      onchange={(e) => { controls.choosePermissionMode(e.currentTarget.value); e.currentTarget.value = controls.cliPermissionMode ?? 'default'; }}>
      {#each controls.permissionModes as m (m.value)}
        <option value={m.value}>{m.label}</option>
      {/each}
    </select>
  </label>
{/if}

<style>
  .claude-config {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    font-size: 0.75rem;
    color: var(--text-muted);
  }

  .claude-config-label {
    color: var(--text-muted);
  }

  .claude-config select {
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0.1rem 0.2rem;
    font-size: 0.75rem;
    max-width: 12rem;
  }

  .claude-config select:disabled {
    opacity: 0.5;
  }
</style>
