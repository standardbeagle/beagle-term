<script lang="ts">
  /**
   * chart: a small bar or line chart for the user to react to. Click a point (or a bar) to annotate
   * it; Shift+click another point of the same series to make it a range. Tag it ("This is wrong",
   * "Why?", "Note"), add words, Add. An overall verdict (looks right / something's off) answers it.
   * Drawn with the same geometry as a `chart` surface (`layoutChart`).
   */
  import { upTo } from '$lib/utils/formats.svelte';
  import { layoutChart, type ChartInput } from '$lib/utils/surface-chart';
  import {
    ANNOTATION_TAGS, annotate, annotationAt, MAX_ANNOTATIONS, type AnnotationTag, type Draft, type InterviewQuestion
  } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const chart = $derived(question.chart);
  const input = $derived<ChartInput | null>(chart ? {
    type: chart.type,
    categories: chart.categories,
    yLabel: chart.yLabel ?? chart.unit,
    xLabel: chart.xLabel,
    series: chart.series
      .map((s) => ({ name: s.label, points: s.values.flatMap((v, i): Array<[number, number]> => (v === null ? [] : [[i, v]])) }))
      .filter((s) => s.points.length)
  } : null);
  const visible = $derived(chart ? chart.series.filter((s) => s.values.some((v) => v !== null)) : []);
  const layout = $derived(input && input.series.length ? layoutChart(input, 520, 200) : null);
  const annotations = $derived(draft.annotations ?? []);

  let series = $state('');
  let from = $state(-1);
  let to = $state(-1);
  let tag = $state<AnnotationTag>('wrong');
  let note = $state('');

  const seriesLabel = (id: string) => chart?.series.find((s) => s.id === id)?.label ?? id;
  const marked = (sid: string, at: number) =>
    annotations.some((a) => a.series === sid && at >= a.from && at <= (a.to ?? a.from)) ||
    (sid === series && at >= from && at <= Math.max(from, to));

  function pick(sid: string, at: number, extend: boolean) {
    if (locked) return;
    if (extend && sid === series && from >= 0 && at !== from) {
      to = Math.max(at, from);
      from = Math.min(at, from);
    } else {
      series = sid;
      from = at;
      to = -1;
    }
  }

  function add() {
    if (!series || from < 0) return;
    if (annotate(question, draft, { series, from, to: to > from ? to : undefined, tag, note })) {
      note = '';
      from = -1;
      to = -1;
    }
  }

  const fmt = (v: number) => `${upTo(v, 2)}${chart?.unit ? ` ${chart.unit}` : ''}`;
</script>

<div class="rc">
  {#if layout && chart}
    <div class="plot">
      <svg viewBox="0 0 {layout.width} {layout.height}" role="group" aria-label="Chart: click a point to annotate it">
        {#each layout.yTicks as t (t.value)}
          <line class="grid" x1={layout.plot.left} x2={layout.plot.right} y1={t.pos} y2={t.pos} />
          <text class="tick" x={layout.plot.left - 4} y={t.pos} text-anchor="end" dominant-baseline="central">{t.label}</text>
        {/each}
        {#each layout.xTicks as t (t.value)}
          <text class="tick" x={t.pos} y={layout.plot.bottom + 12} text-anchor="middle">{t.label}</text>
        {/each}
        {#each layout.series as s (s.index)}
          {@const sid = visible[s.index].id}
          {#if s.path}<path class="line c{s.index % 6}" d={s.path} />{/if}
          {#each s.bars as b, j (j)}
            <rect class="bar c{s.index % 6}" x={b.x} y={b.y} width={b.w} height={Math.max(b.h, 1)} />
          {/each}
          {#each s.points as p (p.at)}
            <circle class="pt c{s.index % 6}" class:marked={marked(sid, p.at)} cx={p.x} cy={p.y} r={chart.type === 'bar' ? 5 : 4.5}
              data-point="{sid}:{p.at}" role="button" tabindex={locked ? -1 : 0}
              aria-label="{s.name} at {chart.categories[p.at]}: {fmt(p.value)}"
              onclick={(e) => pick(sid, p.at, e.shiftKey)}
              onkeydown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick(sid, p.at, e.shiftKey); } }}>
              <title>{s.name} · {chart.categories[p.at]}: {fmt(p.value)}</title>
            </circle>
          {/each}
        {/each}
        {#if layout.series.length > 1}
          {#each layout.series as s (s.index)}
            <g transform="translate({layout.plot.left + 8 + s.index * 110}, {layout.plot.top + 6})">
              <rect class="bar c{s.index % 6}" width="10" height="10" />
              <text class="tick" x="14" y="9">{s.name}</text>
            </g>
          {/each}
        {/if}
      </svg>
    </div>
  {:else}
    <div class="hint">This chart has nothing to draw.</div>
  {/if}

  {#if !locked && chart}
    <div class="ann" data-testid="chart-annotate">
      <div class="row">
        <select aria-label="Series" bind:value={series}>
          <option value="">series…</option>
          {#each chart.series as s (s.id)}<option value={s.id}>{s.label}</option>{/each}
        </select>
        <select aria-label="At" bind:value={from}>
          <option value={-1}>at…</option>
          {#each chart.categories as c, i (i)}<option value={i}>{c}</option>{/each}
        </select>
        <select aria-label="Through (optional)" bind:value={to}>
          <option value={-1}>through… (optional)</option>
          {#each chart.categories as c, i (i)}{#if i > from}<option value={i}>{c}</option>{/if}{/each}
        </select>
      </div>
      <div class="row">
        {#each ANNOTATION_TAGS as t (t.tag)}
          <button type="button" class="chip" aria-pressed={tag === t.tag} onclick={() => (tag = t.tag)}>{t.label}</button>
        {/each}
        <input type="text" placeholder="What about it? (optional)" aria-label="Annotation note" maxlength="1000" bind:value={note}
          onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); add(); } }} />
        <button type="button" class="small" disabled={!series || from < 0 || annotations.length >= MAX_ANNOTATIONS} onclick={add}>Add</button>
      </div>
      <div class="hint">Click a point to annotate it; Shift+click another to make a range.</div>
    </div>
  {/if}

  {#if annotations.length}
    <ol class="list" aria-label="Your annotations">
      {#each annotations as a, i (i)}
        <li>
          <span><b>{seriesLabel(a.series)}</b> at {annotationAt(question, a)}: {ANNOTATION_TAGS.find((t) => t.tag === a.tag)?.label}{a.note ? ` — ${a.note}` : ''}</span>
          {#if !locked}
            <button type="button" class="small" aria-label="Remove annotation {i + 1}"
              onclick={() => (draft.annotations = annotations.filter((_, j) => j !== i))}>×</button>
          {/if}
        </li>
      {/each}
    </ol>
  {/if}

  <div class="row" role="group" aria-label="Your verdict">
    <button type="button" class="chip verdict" aria-pressed={draft.verdict === 'right'} disabled={locked} data-option="right"
      onclick={() => { draft.verdict = 'right'; delete draft.delegated; }}>Looks right</button>
    <button type="button" class="chip verdict" aria-pressed={draft.verdict === 'off'} disabled={locked} data-option="off"
      onclick={() => { draft.verdict = 'off'; delete draft.delegated; }}>Something's off</button>
  </div>
</div>

<style>
  .rc {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .plot {
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
  }
  svg {
    display: block;
    width: 100%;
    height: auto;
  }
  .grid {
    stroke: var(--border-color);
    stroke-width: 0.5;
  }
  .tick {
    fill: var(--fg-muted);
    font-size: 10px;
  }
  .line {
    fill: none;
    stroke-width: 2;
  }
  .c0 { --c: var(--accent); }
  .c1 { --c: var(--accent-green); }
  .c2 { --c: var(--accent-yellow); }
  .c3 { --c: var(--accent-red); }
  .c4 { --c: var(--accent-purple, #a78bfa); }
  .c5 { --c: var(--accent-cyan, #22d3ee); }
  .line {
    stroke: var(--c);
  }
  .bar {
    fill: var(--c);
    opacity: 0.75;
  }
  .pt {
    fill: var(--bg-primary);
    stroke: var(--c);
    stroke-width: 1.5;
    cursor: pointer;
    outline: none;
  }
  .pt:focus-visible,
  .pt:hover {
    stroke-width: 3;
  }
  .pt.marked {
    fill: var(--accent-red);
    stroke: var(--accent-red);
  }
  .ann {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .row {
    display: flex;
    gap: 6px;
    align-items: center;
    flex-wrap: wrap;
  }
  .row input[type='text'] {
    flex: 1;
    min-width: 120px;
    width: auto;
  }
  select {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 4px;
    font: inherit;
    min-height: 28px;
  }
  .chip {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    border-radius: 14px;
    padding: 3px 10px;
    min-height: 28px;
    font: inherit;
    cursor: pointer;
  }
  .chip[aria-pressed='true'] {
    border-color: var(--accent);
    background: color-mix(in srgb, var(--accent) 14%, var(--bg-secondary));
  }
  .verdict {
    min-height: 32px;
    padding: 4px 14px;
  }
  .list {
    margin: 0;
    padding-left: 20px;
  }
  .list li {
    display: flex;
    gap: 6px;
    align-items: center;
  }
  .list li span {
    flex: 1;
  }
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
</style>
