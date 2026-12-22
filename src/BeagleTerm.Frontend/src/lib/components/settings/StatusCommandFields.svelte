<!-- When a status-bar command runs (docs/features/status-items.md), in Settings → Add-ons' form. -->
<script lang="ts">
  import type { StatusDraft } from '$lib/utils/addon-drafts';
  import { MIN_INTERVAL_SECONDS, MAX_TIMEOUT_SECONDS } from '$lib/utils/status-items';
  import Field from './kit/Field.svelte';
  import Segmented from './kit/Segmented.svelte';

  let { draft: d, errors }: { draft: StatusDraft; errors: Record<string, string> } = $props();

  const modes: { value: StatusDraft['mode']; label: string; description: string }[] = [
    { value: 'interval', label: 'Every…', description: 'Run it again and again, on a timer' },
    { value: 'click', label: 'On click', description: 'Run it only when you click the item' },
  ];
</script>

  <div class="editor-grid">
    <Field label="Runs" group>
      {#snippet children({ describedBy })}
        <Segmented options={modes} value={d.mode} {describedBy} onChange={(v) => (d.mode = v)} />
      {/snippet}
    </Field>
    {#if d.mode === 'interval'}
      <Field label="Every (seconds)" error={errors.interval} hint={`At least ${MIN_INTERVAL_SECONDS}. A run still going when the next is due is skipped.`}>
        {#snippet children({ id, describedBy, invalid })}
          <input {id} class="sk-input" inputmode="numeric" bind:value={d.intervalText}
            aria-describedby={describedBy} aria-invalid={invalid} />
        {/snippet}
      </Field>
    {/if}
    <Field label="Timeout (seconds)" optional error={errors.timeout} hint={`Default 10, at most ${MAX_TIMEOUT_SECONDS}. A run past it is stopped.`}>
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input" inputmode="numeric" bind:value={d.timeoutText}
          placeholder="10" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
  </div>

<style>
  .editor-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(12rem, 1fr)); gap: 0 18px; }
</style>
