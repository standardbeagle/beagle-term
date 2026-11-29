<script module lang="ts">
  /** Test fixture for IsolatedRegion.mounted.test.ts: a region whose drawing throws on demand. */
  export const probe = $state({ broken: false, counter: 0 });

  function draw(): string {
    if (probe.broken) throw new Error('region draw failed');
    return 'drawn';
  }
</script>

<script lang="ts">
  import IsolatedRegion from './IsolatedRegion.svelte';

  let { isolated = true }: { isolated?: boolean } = $props();
</script>

{#if isolated}
  <IsolatedRegion name="probe">
    <span data-testid="region">{draw()}</span>
  </IsolatedRegion>
{:else}
  <span data-testid="region">{draw()}</span>
{/if}
<span data-testid="sibling">{probe.counter}</span>
