<script lang="ts">
  import { calculatePercent, extractProgressData, formatProgressDetail } from '$lib/utils/progress';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const progressData = $derived(extractProgressData(data));
  const current = $derived(progressData.current);
  const total = $derived(progressData.total);
  const label = $derived(progressData.label);
  const eta = $derived(progressData.eta);
  const percent = $derived(calculatePercent(current, total));
  const detail = $derived(formatProgressDetail(current, total));
</script>

<div class="widget progress">
  <div class="progress-header">
    {#if label}
      <span class="progress-label">{label}</span>
    {/if}
    <span class="progress-percent">{percent}%</span>
    {#if eta}
      <span class="progress-eta">ETA: {eta}</span>
    {/if}
  </div>
  <div class="progress-bar">
    <div class="progress-fill" style="width: {percent}%"></div>
  </div>
  <div class="progress-detail">
    {detail}
  </div>
</div>

<style>
  .progress {
    border: 1px solid var(--border-color);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: var(--bg-secondary);
  }

  .progress-header {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 6px;
    font-size: 0.85em;
  }

  .progress-label {
    color: var(--fg-primary);
    font-weight: 500;
    flex: 1;
  }

  .progress-percent {
    color: var(--accent);
    font-family: var(--font-mono);
    font-weight: 600;
  }

  .progress-eta {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .progress-bar {
    height: 8px;
    background-color: var(--bg-tertiary);
    border-radius: 4px;
    overflow: hidden;
  }

  .progress-fill {
    height: 100%;
    background-color: var(--accent);
    border-radius: 4px;
    transition: width 0.3s ease;
  }

  .progress-detail {
    margin-top: 4px;
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
    text-align: right;
  }
</style>
