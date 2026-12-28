<script lang="ts">
  /** Why acts on the backlog were refused, in sight of where they were pressed. Shown once: in the open detail, else above the lists. */
  import { workActs } from '$lib/stores/work-acts.svelte';
</script>

{#if workActs.refused.length > 0}
  <div class="said">
    {#each workActs.refused as r (r.about)}
      <p role="alert" data-testid="work-refused"><span>{r.text}</span><button type="button" class="plan-x" aria-label="Put this message away" onclick={() => workActs.putAway(r.about)}>×</button></p>
    {/each}
  </div>
{/if}

<style>
  /* Never so many that the page under them is out of reach. */
  .said { position: sticky; top: 0; z-index: 4; display: grid; gap: 6px; max-height: 40vh; margin: 0 0 12px; overflow-y: auto; }
  p { display: flex; align-items: center; gap: 10px; margin: 0; padding: 8px 12px; border: 1px solid var(--plan-trouble); border-radius: 8px; background: var(--surface-raised); }
  span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
</style>
