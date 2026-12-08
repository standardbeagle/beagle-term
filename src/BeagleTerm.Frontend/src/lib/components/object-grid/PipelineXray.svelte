<script lang="ts">
  /**
   * The pipeline X-ray: one chip per stage above the result — what it emitted (count, shape) and what the next
   * stage did with it (passed, dropped N, transformed). Pressing a chip shows that stage's objects in the grid,
   * with the ones the next stage dropped struck through. Everything here was recorded during the real run
   * (`sm:xray`); nothing is run again.
   */
  import ObjectTable from '../ObjectTable.svelte';
  import type { XrayReport } from '$lib/types/xray';
  import { edgeLabel, samplesNote, shapeSummary, stageCount, stoppedNote } from './xray-strip';

  interface Props {
    report: XrayReport;
    sessionManagerId?: string;
    /** Stable identity of the block (execution id), for the stage grids' own view state. */
    viewKey?: string;
  }

  let { report, sessionManagerId, viewKey }: Props = $props();

  let open = $state<number | null>(null);
  const selected = $derived(open === null ? null : report.stages.find(s => s.index === open) ?? null);
  const dropped = $derived(new Set(selected?.droppedSampleIds ?? []));
</script>

<div class="xray" data-testid="pipeline-xray">
  <div class="xray-strip" role="toolbar" aria-label="Pipeline stages">
    <span class="xray-label" title="What each stage of this pipeline emitted, recorded while it ran">X-ray</span>
    {#each report.stages as stage (stage.index)}
      {@const edge = edgeLabel(stage)}
      <button
        type="button"
        class="xray-chip"
        class:active={open === stage.index}
        class:uncaptured={!stage.captured}
        disabled={!stage.captured}
        aria-pressed={open === stage.index}
        title={`${stage.text}\n${shapeSummary(stage)}`}
        data-testid="xray-stage"
        onclick={() => { open = open === stage.index ? null : stage.index; }}
      >
        <span class="xray-text">{stage.text}</span>
        <span class="xray-count">{stageCount(stage)}</span>
      </button>
      {#if edge}
        <span class="xray-edge" class:filtered={stage.nextStage === 'filtered'} class:stopped={stage.nextStage === 'stopped'}
          title={edge.title} data-testid="xray-edge">{edge.text}</span>
      {/if}
    {/each}
  </div>

  {#if selected}
    <div class="xray-detail" data-testid="xray-detail">
      <div class="xray-shape">
        <span class="xray-shape-main">{shapeSummary(selected)}</span>
        {#if selected.types.length > 1}
          <span class="xray-types">
            {#each selected.types as t (t.name)}<span class="xray-type">{t.name.split('.').pop()} × {t.count}</span>{/each}
          </span>
        {/if}
        {#if selected.properties.length > 0}
          <span class="xray-props" title={selected.properties.join(', ')}>
            {selected.properties.slice(0, 10).join(', ')}{selected.properties.length > 10 ? ', …' : ''}
          </span>
        {/if}
        {#if samplesNote(selected)}<span class="xray-note">{samplesNote(selected)}</span>{/if}
        {#if stoppedNote(selected, report.stages)}<span class="xray-note" data-testid="xray-stopped">{stoppedNote(selected, report.stages)}</span>{/if}
        {#if selected.nextStage === 'filtered'}
          <span class="xray-note dropped-note">Struck through: dropped by the next stage</span>
        {/if}
      </div>
      {#if selected.samples.length > 0}
        <ObjectTable
          objects={selected.samples}
          {sessionManagerId}
          viewKey={viewKey ? `${viewKey}:xray:${selected.index}` : undefined}
          readOnly
          markedIds={dropped}
          markedLabel="Dropped by the next stage"
        />
      {/if}
    </div>
  {/if}
</div>

<style>
  .xray {
    margin: 2px 0 var(--spacing-xs);
    font-size: 0.85em;
  }
  .xray-strip {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
  }
  .xray-label {
    color: var(--fg-secondary);
    text-transform: uppercase;
    letter-spacing: 0.05em;
    font-size: 0.85em;
    margin-right: 2px;
  }
  .xray-chip {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    max-width: 28em;
    padding: 1px 6px;
    border: 1px solid var(--border-color);
    border-radius: 10px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: inherit;
    cursor: pointer;
  }
  .xray-chip:hover:not(:disabled) {
    border-color: var(--accent-blue);
  }
  .xray-chip.active {
    border-color: var(--accent-blue);
    background: color-mix(in srgb, var(--accent-blue) 15%, var(--bg-secondary));
  }
  .xray-chip.uncaptured {
    opacity: 0.55;
    cursor: default;
  }
  .xray-text {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .xray-count {
    color: var(--accent-blue);
    font-weight: 600;
  }
  .xray-edge {
    color: var(--fg-secondary);
  }
  .xray-edge.stopped {
    color: var(--accent-blue);
    font-weight: 600;
  }
  .xray-edge.filtered {
    color: var(--intent-warning, var(--accent-orange, var(--fg-secondary)));
    font-weight: 600;
  }
  .xray-detail {
    margin-top: 4px;
    padding-left: var(--spacing-sm);
    border-left: 2px solid var(--accent-blue);
  }
  .xray-shape {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-sm);
    color: var(--fg-secondary);
  }
  .xray-shape-main {
    color: var(--fg-primary);
  }
  .xray-type {
    margin-right: 6px;
  }
  .xray-props {
    font-family: var(--font-mono);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 40em;
  }
</style>
