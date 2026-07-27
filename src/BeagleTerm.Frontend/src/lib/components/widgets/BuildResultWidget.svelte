<script lang="ts">
  import { extractBuildResultData, getBuildIcon, getBuildLabel, getBuildResultClass } from '$lib/utils/build-result';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const buildData = $derived(extractBuildResultData(data));
  const success = $derived(buildData.success);
  const tool = $derived(buildData.tool);
  const duration = $derived(buildData.duration);
  const icon = $derived(getBuildIcon(success));
  const label = $derived(getBuildLabel(success));
  const resultClass = $derived(getBuildResultClass(success));
</script>

<div class="widget build-result" class:success={resultClass === 'success'} class:failure={resultClass === 'failure'}>
  <div class="banner">
    <span class="icon">{icon}</span>
    <span class="label">{label}</span>
    {#if tool}
      <span class="tool-badge">{tool}</span>
    {/if}
    {#if duration}
      <span class="duration">{duration}</span>
    {/if}
  </div>
</div>

<style>
  .build-result {
    border-radius: 6px;
    overflow: hidden;
  }

  .banner {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    font-size: 0.85em;
  }

  .success .banner {
    background-color: color-mix(in srgb, var(--intent-success) 12%, var(--bg-primary));
    border: 1px solid var(--intent-success);
    border-radius: 6px;
  }

  .failure .banner {
    background-color: color-mix(in srgb, var(--intent-error) 12%, var(--bg-primary));
    border: 1px solid var(--intent-error);
    border-radius: 6px;
  }

  .icon {
    font-weight: bold;
  }

  .success .icon { color: var(--intent-success); }
  .failure .icon { color: var(--intent-error); }

  .label {
    font-weight: 600;
  }

  .success .label { color: var(--intent-success); }
  .failure .label { color: var(--intent-error); }

  .tool-badge {
    font-size: 0.8em;
    padding: 1px 6px;
    border-radius: 3px;
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
  }

  .duration {
    margin-left: auto;
    font-size: 0.8em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }
</style>
