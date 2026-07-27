<script lang="ts">
  import { extractTestResultData, getFailBarWidth, getSkipBarWidth } from '$lib/utils/test-result';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const result = $derived(extractTestResultData(data));
</script>

<div class="widget test-result" class:success={result.isSuccess} class:failure={!result.isSuccess}>
  <div class="widget-header">
    <span class="widget-title">{result.isSuccess ? 'Tests Passed' : 'Tests Failed'}</span>
    {#if result.duration}
      <span class="duration">{result.duration}</span>
    {/if}
  </div>
  <div class="bar-container">
    <div class="bar">
      {#if result.passed > 0}
        <div class="bar-segment pass" style="width: {result.passPercent}%"></div>
      {/if}
      {#if result.failed > 0}
        <div class="bar-segment fail" style="width: {getFailBarWidth(result.failed, result.total)}%"></div>
      {/if}
      {#if result.skipped > 0}
        <div class="bar-segment skip" style="width: {getSkipBarWidth(result.skipped, result.total)}%"></div>
      {/if}
    </div>
  </div>
  <div class="counts">
    <span class="count pass-count">{result.passed} passed</span>
    {#if result.failed > 0}
      <span class="count fail-count">{result.failed} failed</span>
    {/if}
    {#if result.skipped > 0}
      <span class="count skip-count">{result.skipped} skipped</span>
    {/if}
  </div>
  {#if result.file}
    <div class="file-info">
      <code>{result.file}</code>
    </div>
  {/if}
</div>

<style>
  .test-result {
    border-radius: 6px;
    padding: 8px 12px;
  }

  .test-result.success {
    border: 1px solid var(--intent-success);
    background-color: color-mix(in srgb, var(--intent-success) 5%, var(--bg-primary));
  }

  .test-result.failure {
    border: 1px solid var(--intent-error);
    background-color: color-mix(in srgb, var(--intent-error) 5%, var(--bg-primary));
  }

  .widget-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    margin-bottom: 6px;
  }

  .widget-title {
    font-weight: 600;
    font-size: 0.85em;
  }

  .success .widget-title { color: var(--intent-success); }
  .failure .widget-title { color: var(--intent-error); }

  .duration {
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .bar-container {
    margin-bottom: 6px;
  }

  .bar {
    display: flex;
    height: 6px;
    border-radius: 3px;
    overflow: hidden;
    background-color: var(--bg-tertiary);
  }

  .bar-segment {
    transition: width 0.3s ease;
  }

  .bar-segment.pass { background-color: var(--intent-success); }
  .bar-segment.fail { background-color: var(--intent-error); }
  .bar-segment.skip { background-color: var(--border-strong); }

  .counts {
    display: flex;
    gap: 12px;
    font-size: 0.8em;
  }

  .count { font-family: var(--font-mono); }
  .pass-count { color: var(--intent-success); }
  .fail-count { color: var(--intent-error); }
  .skip-count { color: var(--fg-muted); }

  .file-info {
    margin-top: 4px;
    font-size: 0.75em;
    color: var(--fg-muted);
  }

  .file-info code {
    font-family: var(--font-mono);
  }
</style>
