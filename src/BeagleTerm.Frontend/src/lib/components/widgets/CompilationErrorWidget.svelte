<script lang="ts">
	import { extractCompilationErrorData, formatLocation, getErrorIcon } from '$lib/utils/compilation-error';

	interface Props {
		data: Record<string, unknown>;
	}

	let { data }: Props = $props();

	const error = $derived(extractCompilationErrorData(data));
	const location = $derived(formatLocation(error.file, error.line, error.column));
</script>

<div class="widget compilation-error">
  <div class="widget-header">
    <span class="error-icon">{getErrorIcon()}</span>
    {#if error.code}
      <span class="error-code">{error.code}</span>
    {/if}
    <span class="error-msg">{error.errorMessage}</span>
  </div>
  {#if location}
    <div class="location">
      <code>{location}</code>
    </div>
  {/if}
</div>

<style>
  .compilation-error {
    border: 1px solid var(--intent-error);
    border-radius: 6px;
    padding: 8px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 5%, var(--bg-primary));
  }

  .widget-header {
    display: flex;
    align-items: baseline;
    gap: 6px;
    flex-wrap: wrap;
  }

  .error-icon {
    color: var(--intent-error);
    font-size: 0.9em;
  }

  .error-code {
    font-family: var(--font-mono);
    font-size: 0.8em;
    color: var(--intent-error);
    background-color: var(--bg-tertiary);
    padding: 1px 4px;
    border-radius: 3px;
  }

  .error-msg {
    font-size: 0.85em;
    color: var(--fg-primary);
  }

  .location {
    margin-top: 4px;
  }

  .location code {
    font-family: var(--font-mono);
    font-size: 0.8em;
    color: var(--accent);
    cursor: pointer;
  }

  .location code:hover {
    text-decoration: underline;
  }
</style>
