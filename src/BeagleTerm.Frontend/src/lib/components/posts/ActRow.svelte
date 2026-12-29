<script lang="ts">
  /** The row of buttons under a question, a message or a surface: one look and one footer for all of them, touch included. */
  import type { Snippet } from 'svelte';

  interface Props {
    children: Snippet;
  }

  let { children }: Props = $props();
</script>

<div class="acts" data-testid="act-row">{@render children()}</div>

<style>
  .acts {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 8px 14px;
    border-top: 1px solid var(--border);
  }
  .acts:not(:has(:global(button))) {
    display: none;
  }
  .acts :global(button) {
    min-height: 28px;
    max-width: 100%;
    padding: 4px 12px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  .acts :global(button:hover:not(:disabled)) {
    border-color: var(--accent-blue);
  }
  .acts :global(button:focus-visible) {
    outline: 2px solid var(--accent-blue);
    outline-offset: 1px;
  }
  .acts :global(button.primary) {
    border-color: var(--accent);
    background: var(--accent);
    color: var(--bg-primary);
  }
  .acts :global(button.danger) {
    border-color: var(--accent-red);
    color: var(--accent-red);
  }
  /* Puts the item away, or takes a choice back: a button like the others, quieter. */
  .acts :global(button.link) {
    background: transparent;
    color: var(--text-muted);
  }
  .acts :global(button.pressed) {
    border-color: var(--accent-blue);
  }
  .acts :global(button:disabled) {
    opacity: 0.5;
    cursor: default;
  }
  /* The answer that was given stays readable while the others are quiet. */
  .acts :global(button.chosen:disabled) {
    opacity: 1;
    border-color: var(--accent-green);
    background: transparent;
    color: var(--text-primary);
    font-weight: 600;
  }
  /* A narrow panel: closer together, so that an interview's six buttons need no third row at 390 px (question-panel-room.spec.ts). */
  @container (max-width: 420px) {
    .acts {
      gap: 6px;
      padding-block: 4px;
    }
    .acts :global(button) {
      padding-inline: 9px;
    }
  }
  @media (pointer: coarse) {
    .acts :global(button) {
      min-height: 44px;
    }
  }
</style>
