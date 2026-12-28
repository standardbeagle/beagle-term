<script lang="ts" generics="T extends string | number">
  /** One of a few, all of them on screen: a period, a way to group. */
  interface Props { label: string; options: ReadonlyArray<{ id: T; name: string }>; value: T; onPick: (id: T) => void }
  let { label, options, value, onPick }: Props = $props();
</script>

<div class="plan-switch" role="group" aria-label={label}>
  {#each options as o (o.id)}
    <button type="button" aria-pressed={o.id === value} onclick={() => onPick(o.id)}>{o.name}</button>
  {/each}
</div>

<style>
  .plan-switch { display: flex; flex: none; border: 1px solid var(--border-strong); border-radius: 6px; }
  button { flex: 1; min-height: 28px; padding: 4px 11px; border: 0; background: none; color: inherit; font: inherit; white-space: nowrap; cursor: pointer; }
  button + button { border-left: 1px solid var(--border-strong); }
  button:first-child { border-radius: 5px 0 0 5px; }
  button:last-child { border-radius: 0 5px 5px 0; }
  button:hover { background: var(--surface-hover); }
  button[aria-pressed='true'] { background: var(--surface-selected); font-weight: 600; box-shadow: inset 0 -2px 0 var(--accent); }
  :global([data-input-mode='touch']) button { min-height: 44px; padding-inline: 15px; }
</style>
