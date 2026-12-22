<script lang="ts">
  /**
   * statechart: the agent's picture of a lifecycle, for the user to confirm or correct. Click a state
   * or an arrow (or Tab to it and press Enter) to rename it, remove it, or say it is wrong; "Add an
   * arrow" adds a transition the agent missed. The answer is `{confirmed, corrections}`.
   */
  import {
    confirmChart, correct, correctionText, uncorrect, type Correction, type Draft, type InterviewQuestion
  } from '../interview-model';
  import { layoutStatechart } from '../statechart-layout';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const layout = $derived(layoutStatechart(question.states, question.arrows));
  const marker = $derived(`sc-arrow-${question.id.replace(/[^A-Za-z0-9_-]/g, '_')}`);
  const corrections = $derived(draft.corrections ?? []);

  let selected = $state<{ target: 'state' | 'arrow'; id: string } | null>(null);
  let renameTo = $state('');
  let wrongNote = $state('');
  let addFrom = $state('');
  let addTo = $state('');
  let addLabel = $state('');

  const flagged = (target: 'state' | 'arrow', id: string, op?: Correction['op']) =>
    corrections.some((c) => c.op !== 'add' && c.target === target && c.id === id && (!op || c.op === op));
  const renamed = (target: 'state' | 'arrow', id: string) => {
    const c = [...corrections].reverse().find((x) => x.op === 'rename' && x.target === target && x.id === id);
    return c && c.op === 'rename' ? c.to : undefined;
  };
  const selectedName = $derived.by(() => {
    if (!selected) return '';
    const { target, id } = selected;
    if (target === 'state') return question.states.find((s) => s.id === id)?.label ?? id;
    const a = question.arrows.find((x) => x.id === id);
    const name = (sid: string) => question.states.find((s) => s.id === sid)?.label ?? sid;
    return a ? `${name(a.from)} → ${name(a.to)}${a.label ? ` (${a.label})` : ''}` : id;
  });

  function select(target: 'state' | 'arrow', id: string) {
    if (locked) return;
    selected = selected?.target === target && selected.id === id ? null : { target, id };
    renameTo = '';
    wrongNote = '';
  }

  function keyed(e: KeyboardEvent, target: 'state' | 'arrow', id: string) {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      select(target, id);
    }
  }

  function apply(op: 'rename' | 'remove' | 'wrong') {
    if (!selected) return;
    const { target, id } = selected;
    if (op === 'rename') {
      const to = renameTo.trim().slice(0, 200);
      if (!to) return;
      correct(draft, { op, target, id, to });
    } else if (op === 'wrong') {
      const note = wrongNote.trim().slice(0, 1000);
      correct(draft, note ? { op, target, id, note } : { op, target, id });
    } else {
      correct(draft, { op, target, id });
    }
    selected = null;
  }

  function addArrow() {
    if (!addFrom || !addTo) return;
    const label = addLabel.trim().slice(0, 200);
    correct(draft, label ? { op: 'add', from: addFrom, to: addTo, label } : { op: 'add', from: addFrom, to: addTo });
    addLabel = '';
  }

  const breakText = (v: string | true | undefined) => (v === true ? '' : v ?? '');
</script>

<div class="sc">
  <div class="canvas">
    <svg viewBox="0 0 {layout.width} {layout.height}" width={layout.width} height={layout.height} role="group"
      aria-label="The lifecycle as the agent understands it">
      <defs>
        <marker id={marker} viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse">
          <path d="M0,0L10,5L0,10z" fill="currentColor" />
        </marker>
      </defs>
      {#each layout.arrows as a (a.id)}
        {@const label = renamed('arrow', a.id) ?? a.label ?? ''}
        {@const why = a.breaks !== undefined ? `breaks ${breakText(a.breaks)}`.trim() : a.mayBreak !== undefined ? `may break ${breakText(a.mayBreak)}`.trim() : ''}
        <g class="arrow" class:breaks={a.breaks !== undefined} class:maybreak={a.mayBreak !== undefined}
          class:removed={flagged('arrow', a.id, 'remove')} class:wrong={flagged('arrow', a.id, 'wrong')}
          class:sel={selected?.target === 'arrow' && selected.id === a.id}
          data-arrow={a.id} role="button" tabindex={locked ? -1 : 0} aria-label="Arrow {a.id}: {label || 'unlabelled'}{why ? `, ${why}` : ''}"
          onclick={() => select('arrow', a.id)} onkeydown={(e) => keyed(e, 'arrow', a.id)}>
          <path class="hit" d={a.path} />
          <path class="line" d={a.path} marker-end="url(#{marker})" />
          {#if label || why}
            <text x={a.labelX} y={a.labelY} text-anchor="middle" dy="-3">{label}{#if why}<tspan class="why" x={a.labelX} dy="12">⚠ {why}</tspan>{/if}</text>
          {/if}
        </g>
      {/each}
      {#each layout.states as s (s.id)}
        <g class="state" class:removed={flagged('state', s.id, 'remove')} class:wrong={flagged('state', s.id, 'wrong')}
          class:sel={selected?.target === 'state' && selected.id === s.id}
          data-state={s.id} role="button" tabindex={locked ? -1 : 0} aria-label="State {s.label}{s.detail ? `: ${s.detail}` : ''}"
          onclick={() => select('state', s.id)} onkeydown={(e) => keyed(e, 'state', s.id)}>
          <title>{s.detail ?? s.label}</title>
          <rect x={s.x} y={s.y} width={s.w} height={s.h} rx="8" class:initial={s.initial} class:final={s.final} />
          {#if s.final}<rect x={s.x + 3} y={s.y + 3} width={s.w - 6} height={s.h - 6} rx="6" class="inner" />{/if}
          <text x={s.x + s.w / 2} y={s.y + s.h / 2} text-anchor="middle" dominant-baseline="central">{renamed('state', s.id) ?? s.label}</text>
        </g>
      {/each}
    </svg>
  </div>

  {#if selected && !locked}
    <div class="edit" data-testid="statechart-edit">
      <span class="what">{selected.target === 'state' ? 'State' : 'Arrow'}: <b>{selectedName}</b></span>
      <div class="row">
        <input type="text" placeholder="New name" aria-label="New name" maxlength="200" bind:value={renameTo}
          onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); apply('rename'); } }} />
        <button type="button" class="small" disabled={!renameTo.trim()} onclick={() => apply('rename')}>Rename</button>
        <button type="button" class="small" onclick={() => apply('remove')}>Remove</button>
      </div>
      <div class="row">
        <input type="text" placeholder="What is wrong with it? (optional)" aria-label="What is wrong" maxlength="1000" bind:value={wrongNote} />
        <button type="button" class="small" onclick={() => apply('wrong')}>This is wrong</button>
      </div>
    </div>
  {/if}

  {#if !locked}
    <div class="row add">
      <span class="hint">Missing an arrow?</span>
      <select aria-label="Arrow from" bind:value={addFrom}>
        <option value="">from…</option>
        {#each question.states as s (s.id)}<option value={s.id}>{s.label}</option>{/each}
      </select>
      <select aria-label="Arrow to" bind:value={addTo}>
        <option value="">to…</option>
        {#each question.states as s (s.id)}<option value={s.id}>{s.label}</option>{/each}
      </select>
      <input type="text" placeholder="on what? (optional)" aria-label="Arrow label" maxlength="200" bind:value={addLabel} />
      <button type="button" class="small" disabled={!addFrom || !addTo} onclick={addArrow}>Add arrow</button>
    </div>
  {/if}

  {#if corrections.length}
    <ol class="corrections" aria-label="Your corrections">
      {#each corrections as c, i (i)}
        <li>
          <span>{correctionText(question, c)}</span>
          {#if !locked}<button type="button" class="small" aria-label="Undo: {correctionText(question, c)}" onclick={() => uncorrect(draft, i)}>×</button>{/if}
        </li>
      {/each}
    </ol>
  {/if}

  <div class="row verdict">
    <button type="button" class="chip" aria-pressed={!!draft.confirmed && !corrections.length} disabled={locked}
      data-option="confirm" onclick={() => confirmChart(draft)}>Looks right as drawn</button>
    <span class="hint">{corrections.length ? `${corrections.length} correction${corrections.length > 1 ? 's' : ''}` : 'or click a state or an arrow to correct it'}</span>
  </div>
</div>

<style>
  .sc {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .canvas {
    overflow-x: auto;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    background: var(--bg-secondary);
    color: var(--fg-muted);
  }
  svg {
    display: block;
    max-width: 100%;
    height: auto;
    font: 12px var(--font-ui);
  }
  .state rect {
    fill: var(--bg-primary);
    stroke: var(--border-color);
    stroke-width: 1.5;
  }
  .state rect.initial {
    stroke: var(--accent);
    stroke-width: 2;
  }
  .state rect.inner {
    fill: none;
  }
  .state text {
    fill: var(--fg-primary);
  }
  .state,
  .arrow {
    cursor: pointer;
    outline: none;
  }
  .state:focus-visible rect,
  .state.sel rect {
    stroke: var(--accent);
    stroke-width: 2.5;
  }
  .arrow .line {
    fill: none;
    stroke: currentColor;
    stroke-width: 1.5;
  }
  .arrow .hit {
    fill: none;
    stroke: transparent;
    stroke-width: 12;
  }
  .arrow text {
    fill: var(--fg-primary);
    font-size: 11px;
    paint-order: stroke;
    stroke: var(--bg-secondary);
    stroke-width: 3px;
  }
  .arrow .why {
    fill: var(--accent-red);
  }
  .arrow.breaks .line {
    stroke: var(--accent-red);
    stroke-dasharray: 5 3;
  }
  .arrow.maybreak .line {
    stroke: var(--accent-yellow);
    stroke-dasharray: 2 3;
  }
  .arrow.sel .line,
  .arrow:focus-visible .line {
    stroke: var(--accent);
    stroke-width: 2.5;
  }
  .removed {
    opacity: 0.35;
  }
  .wrong rect,
  .wrong .line {
    stroke: var(--accent-red) !important;
  }
  .edit {
    border: 1px solid var(--accent);
    border-radius: 4px;
    padding: 6px 8px;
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
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
  .corrections {
    margin: 0;
    padding-left: 20px;
  }
  .corrections li {
    display: flex;
    gap: 6px;
    align-items: center;
  }
  .corrections li span {
    flex: 1;
  }
  .chip {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    border-radius: 14px;
    padding: 4px 12px;
    min-height: 32px;
    font: inherit;
    cursor: pointer;
  }
  .chip[aria-pressed='true'] {
    border-color: var(--accent-green);
    background: color-mix(in srgb, var(--accent-green) 14%, var(--bg-secondary));
  }
</style>
