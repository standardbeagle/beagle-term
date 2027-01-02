<script lang="ts">
  /** The conflicts of one file: both sides of each, and which of them to keep. */
  import type { ConflictParseResult } from '$lib/utils/merge-conflict';
  import type { conflictSides } from './git-conflict';

  interface Props {
    regions: ConflictParseResult['regions'];
    /** What each side is called, and where it comes from. */
    sides: ReturnType<typeof conflictSides>;
    onResolve: (index: number, choice: 'ours' | 'theirs' | 'both') => void;
  }

  let { regions, sides, onResolve }: Props = $props();
</script>

<div class="conflict-regions">
  {#each regions as region, i}
    <div class="conflict-region" class:resolved={region.resolution !== null}>
      <div class="region-header">
        <span class="region-label">Conflict {i + 1}</span>
        <div class="region-actions">
          <button type="button" class="resolve-btn" class:active={region.resolution === 'ours'}
            onclick={() => onResolve(i, 'ours')}>
            Use {sides.ours.name}
          </button>
          <button type="button" class="resolve-btn" class:active={region.resolution === 'theirs'}
            onclick={() => onResolve(i, 'theirs')}>
            Use {sides.theirs.name}
          </button>
          <button type="button" class="resolve-btn" class:active={region.resolution === 'both'}
            onclick={() => onResolve(i, 'both')}>
            Use both
          </button>
        </div>
      </div>

      <div class="region-content">
        <div class="side ours-side" class:chosen={region.resolution === 'ours' || region.resolution === 'both'}>
          <div class="side-label">
            <span class="side-tag ours-tag">From {sides.ours.name}</span>
            {#if sides.ours.detail || region.oursLabel}
              <span class="side-ref" title={sides.ours.detail || region.oursLabel}>{sides.ours.detail || region.oursLabel}</span>
            {/if}
          </div>
          <pre class="side-code">{region.ours || '(empty)'}</pre>
        </div>

        {#if region.base !== null}
          <div class="side base-side">
            <div class="side-label">
              <span class="side-tag base-tag">Base</span>
            </div>
            <pre class="side-code">{region.base || '(empty)'}</pre>
          </div>
        {/if}

        <div class="side theirs-side" class:chosen={region.resolution === 'theirs' || region.resolution === 'both'}>
          <div class="side-label">
            <span class="side-tag theirs-tag">From {sides.theirs.name}</span>
            {#if sides.theirs.detail || region.theirsLabel}
              <span class="side-ref" title={sides.theirs.detail || region.theirsLabel}>{sides.theirs.detail || region.theirsLabel}</span>
            {/if}
          </div>
          <pre class="side-code">{region.theirs || '(empty)'}</pre>
        </div>
      </div>
    </div>
  {/each}
</div>

<style>
  /* ── Conflict regions ──────────────────── */
  .conflict-regions {
    padding: 0;
  }

  .conflict-region {
    border-bottom: 1px solid var(--border-color);
  }

  .conflict-region:last-child { border-bottom: none; }

  .conflict-region.resolved {
    opacity: 0.7;
  }

  .region-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 4px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 6%, var(--bg-secondary));
    border-bottom: 1px solid var(--border-color);
  }

  .conflict-region.resolved .region-header {
    background-color: color-mix(in srgb, var(--intent-success) 6%, var(--bg-secondary));
  }

  .region-label {
    font-size: 0.85em;
    font-weight: 500;
    color: var(--fg-muted);
  }

  .region-actions {
    display: flex;
    gap: 3px;
  }

  .resolve-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.1s;
  }

  .resolve-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--fg-muted);
  }

  .resolve-btn.active {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-tertiary));
    border-color: var(--accent);
    color: var(--accent);
    font-weight: 500;
  }

  .region-content {
    display: flex;
    gap: 0;
  }

  .side {
    flex: 1;
    min-width: 0;
    border-right: 1px solid var(--border-color);
  }

  .side:last-child { border-right: none; }

  .side.chosen {
    background-color: color-mix(in srgb, var(--accent) 5%, var(--bg-secondary));
  }

  .side-label {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 8px;
    border-bottom: 1px solid var(--border-color);
    background-color: var(--bg-tertiary);
  }

  .side-tag {
    padding: 1px 5px;
    border-radius: 2px;
    font-size: 0.75em;
    font-weight: 600;
    white-space: nowrap;
  }

  .ours-tag {
    background-color: color-mix(in srgb, var(--accent) 20%, var(--bg-secondary));
    color: var(--accent);
  }

  .theirs-tag {
    background-color: color-mix(in srgb, var(--intent-success) 20%, var(--bg-secondary));
    color: var(--intent-success);
  }

  .base-tag {
    background-color: color-mix(in srgb, var(--fg-muted) 15%, var(--bg-secondary));
    color: var(--fg-muted);
  }

  .side-ref {
    font-size: 0.8em;
    color: var(--fg-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .side-code {
    margin: 0;
    padding: 6px 8px;
    font-size: 0.9em;
    line-height: 1.4;
    white-space: pre-wrap;
    word-break: break-word;
    color: var(--fg-primary);
    min-height: 24px;
    overflow-x: auto;
  }

  .ours-side .side-code {
    background-color: color-mix(in srgb, var(--accent) 4%, var(--bg-primary));
  }

  .theirs-side .side-code {
    background-color: color-mix(in srgb, var(--intent-success) 4%, var(--bg-primary));
  }

  .base-side .side-code {
    background-color: var(--bg-primary);
    color: var(--fg-secondary);
  }
</style>
