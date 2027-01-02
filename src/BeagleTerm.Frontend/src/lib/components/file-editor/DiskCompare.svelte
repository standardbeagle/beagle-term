<script lang="ts">
  /** The file on disk beside the user's changes, line by line. */
  import { diffLines } from '$lib/utils/editor-file';

  let { disk, missing, draft }: { disk: string; missing: boolean; draft: string } = $props();

  const diff = $derived(diffLines(disk, draft));
</script>

<div class="editor-compare" aria-label="Disk copy compared with your changes">
  <div class="compare-legend">
    {#if missing}
      The file no longer exists on disk. Everything below is only in your changes.
    {:else}
      <span class="legend-disk">− on disk only</span> <span class="legend-draft">+ in your changes only</span>
    {/if}
  </div>
  <pre class="compare-body">{#if diff}{#each diff as line, index (index)}<span class="diff-line diff-{line.kind}">{line.kind === 'disk' ? '− ' : line.kind === 'draft' ? '+ ' : '  '}{line.text}
</span>{/each}{:else}<span class="diff-line diff-disk">{disk}</span>{/if}</pre>
</div>

<style>
  .editor-compare {
    max-height: 40%;
    overflow: auto;
    flex-shrink: 0;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-secondary);
  }

  .compare-legend {
    position: sticky;
    top: 0;
    padding: 2px var(--spacing-sm);
    background-color: var(--bg-tertiary);
    color: var(--fg-muted);
    font-size: 0.8em;
  }

  .legend-disk { color: var(--accent-red); }
  .legend-draft { color: var(--accent-green); }

  .compare-body {
    margin: 0;
    padding: var(--spacing-xs) var(--spacing-sm);
    font-size: calc(13 * var(--px));
    white-space: pre-wrap;
    word-break: break-all;
  }

  .diff-disk {
    color: var(--accent-red);
    background-color: color-mix(in srgb, var(--accent-red) 10%, transparent);
  }

  .diff-draft {
    color: var(--accent-green);
    background-color: color-mix(in srgb, var(--accent-green) 10%, transparent);
  }

  .diff-same {
    color: var(--fg-muted);
  }
</style>
