<script lang="ts">
  /** Why the last act on the backlog was refused, in sight of where it was pressed. Shown once: in the open detail, else above the lists. */
  import { workActs } from '$lib/stores/work-acts.svelte';
</script>

{#if workActs.refused}
  <p role="alert" data-testid="work-refused"><span>{workActs.refused}</span><button type="button" class="plan-x" aria-label="Put this message away" onclick={() => workActs.putAway()}>×</button></p>
{/if}

<style>
  p {
    position: sticky; top: 0; z-index: 4; display: flex; align-items: center; gap: 10px; margin: 0 0 12px; padding: 8px 12px;
    border: 1px solid var(--plan-trouble); border-radius: 8px; background: var(--surface-raised);
  }
  span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
</style>
