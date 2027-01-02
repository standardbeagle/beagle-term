<script lang="ts">
  /**
   * The tasks as boxes from left to right with a line for each wait: solid where one needs the other's result, dashed where both change the same
   * files. What holds up the most is marked. A task keeps its place while the picture is open (utils/task-graph-layout.ts).
   *
   * Every box is a button that says in words what its lines show; the lines themselves are hidden from a screen reader.
   */
  import { tick } from 'svelte';
  import { boxToward, layoutTasks, linePath, type Layout, type Placement } from '$lib/utils/task-graph-layout';
  import { countsOf, spokenTask, taskLine, type TaskGroup, type TaskNode, type TaskPicture } from '$lib/utils/task-graph';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { plural } from '$lib/utils/plan-words';
  import FinishedFold from './FinishedFold.svelte';
  import GroupName from './GroupName.svelte';
  import TaskMark from './TaskMark.svelte';

  interface Props {
    picture: TaskPicture;
    placement: Placement;
    groups: TaskGroup[];
    ofProjects: boolean;
    now: number;
    picked: string | null;
    isHit: (t: TaskNode) => boolean;
    finishedOf: (g: TaskGroup) => TaskNode[];
    isUnfolded: (g: TaskGroup) => boolean;
    onFold: (g: TaskGroup) => void;
    onPick: (t: TaskNode) => void;
  }
  let { picture, placement, groups, ofProjects, now, picked, isHit, finishedOf, isUnfolded, onFold, onPick }: Props = $props();

  /** A box for the scroll bar, which must not change the width that the picture is laid out in. */
  const SCROLL_BAR = 14;
  let [width, height] = $state([0, 0]);
  const named = $derived(groups.length > 1 || (groups[0]?.key ?? '') !== '');
  const labelLines = (g: TaskGroup) => (named ? Math.ceil(g.name.length / 14) * 1.15 + Math.ceil(countsOf(g.open).length / 17) + (g.finished.length > 0 ? 1.3 : 0) : 0);

  /** The size of the boxes stays while the room and the grouping do: a task more or less must not make all of them jump. */
  let settled: { of: string; size: number } | null = null;
  const layout = $derived.by((): Layout | null => {
    if (width === 0) return null;
    const of = `${width} ${height} ${named} ${groups.map((g) => g.key).join('|').length > 0}`;
    const l = layoutTasks(groups, placement, { width: width - SCROLL_BAR, height: height - (named ? 0 : 34) }, { finishedOf, labelLines, finishedRow: inputMode.touch ? 46 : undefined, size: settled?.of === of ? settled.size : undefined });
    settled = { of, size: l.size };
    return l;
  });

  const lanes = $derived(new Map([...new Set(picture.links.map((l) => l.from))].map((key, i) => [key, i])));
  const steps = $derived(new Set((picture.chain?.keys ?? []).slice(1).map((key, i) => `${picture.chain!.keys[i]}>${key}`)));
  const inChain = $derived(new Set(picture.chain?.keys ?? []));
  const lines = $derived(!layout ? [] : picture.links.flatMap((l) => {
    const [a, b] = [layout.spots.get(l.from), layout.spots.get(l.to)];
    return l.open && a && b ? [{ ...l, id: `${l.from}>${l.to}`, path: linePath(a, b, layout, lanes.get(l.from) ?? 0), holds: steps.has(`${l.from}>${l.to}`) }] : [];
  }).sort((a, b) => Number(a.holds) - Number(b.holds)));

  /** The task whose lines stand out. */
  let pointed = $state<string | null>(null);
  const near = $derived(pointed ?? picture.tasks.find((t) => t.id === picked)?.key ?? null);
  const fades = $derived(near !== null && lines.some((l) => l.from === near || l.to === near));

  let canvas = $state<HTMLElement>();
  /** One stop for Tab: the picked box, else the one that was last on, else the first. */
  let last = $state<string | null>(null);
  const stop = $derived.by(() => {
    const spots = layout?.spots;
    const key = picture.tasks.find((t) => t.id === picked)?.key ?? last;
    return key && spots?.has(key) ? key : ([...(spots?.keys() ?? [])][0] ?? null);
  });
  async function onKeydown(e: KeyboardEvent, key: string) {
    if (e.ctrlKey || e.altKey || e.metaKey || !layout) return;
    const to = boxToward(layout.spots, key, e.key);
    if (!e.key.startsWith('Arrow')) return;
    e.preventDefault();
    if (!to) return;
    last = to;
    await tick();
    canvas?.querySelector<HTMLElement>(`[data-key="${CSS.escape(to)}"]`)?.focus();
  }
  const id = $props.id();
</script>

<div class="room" bind:offsetWidth={width} bind:offsetHeight={height}>
  <!-- svelte-ignore a11y_no_noninteractive_tabindex (it scrolls, so the keyboard must reach it where it has no box) -->
  <div class="scroll" role="group" aria-label="Tasks, and what each waits for" tabindex={layout && layout.spots.size === 0 ? 0 : undefined} data-testid="task-picture">
    {#if layout}
      <div class="canvas" data-rich={layout.rich} style:width={`${layout.width}px`} style:height={`${layout.height + (named ? 0 : 34)}px`} bind:this={canvas}>
        {#each layout.bands as b (b.group.key)}
          <section class="band" class:named aria-label={b.group.name || 'Tasks'} data-testid="task-group" data-group={b.group.name} style:top={`${b.y}px`} style:height={`${b.height}px`}>
            {#if named}
              <div class="label"><h3><GroupName group={b.group} {ofProjects} /></h3><p>{countsOf(b.group.open)}</p><FinishedFold group={b.group} unfolded={isUnfolded(b.group)} {onFold} /></div>
            {/if}
          </section>
        {/each}
        <svg class="lines" width={layout.width} height={layout.height} aria-hidden="true">
          <defs>
            {#each [['needs', 'var(--text-primary)'], ['holds', 'var(--plan-trouble)']] as [name, fill] (name)}
              <marker id="{id}-{name}" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse" orient="auto"><path d="M0 0L8 4L0 8z" style:fill /></marker>
            {/each}
            <marker id="{id}-files" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse"><circle cx="4" cy="4" r="3" /></marker>
          </defs>
          {#each lines as l (l.id)}
            <path d={l.path} data-testid="task-line" data-from={l.from} data-to={l.to} data-kind={l.kind} class:holds={l.holds} class:off={fades && l.from !== near && l.to !== near}
              marker-end={`url(#${id}-${l.holds ? 'holds' : l.kind === 'files' ? 'files' : 'needs'})`} />
          {/each}
        </svg>
        {#each groups as g (g.key)}
          {#each g.open as t (t.key)}
            {@const s = layout.spots.get(t.key)}
            {#if s}
              <button type="button" class="box" class:holds={inChain.has(t.key)} class:dim={!isHit(t)} data-testid="task-box" data-key={t.key} data-task={t.id} data-state={t.state}
                style:left={`${s.x}px`} style:top={`${s.y}px`} style:width={`${layout.nodeWidth}px`} style:height={`${layout.nodeHeight}px`}
                tabindex={t.key === stop ? 0 : -1} aria-current={picked === t.id ? 'true' : undefined} title={t.title}
                onclick={() => onPick(t)} onkeydown={(e) => onKeydown(e, t.key)} onfocus={() => { last = pointed = t.key; }} onblur={() => { pointed = null; }}
                onmouseenter={() => { pointed = t.key; }} onmouseleave={() => { pointed = null; }}>
                <TaskMark state={t.state} />
                <span class="tx"><span class="title">{t.title}</span>{#if layout.rich > 0}<span class="line" aria-hidden="true">{taskLine(t, now)}</span>{/if}<span class="plan-sr">. {spokenTask(t, picture, now)}</span></span>
                {#if t.holds > 1 && t.state !== 'finished'}<span class="more" aria-hidden="true" title={`${plural(t.holds, 'task waits', 'tasks wait')} for it`}>+{t.holds}</span>{/if}
              </button>
            {/if}
          {/each}
        {/each}
        {#each layout.bands as b (b.group.key)}
          {#each b.finished as f (f.task.key)}
            <button type="button" class="ended" aria-current={picked === f.task.id ? 'true' : undefined} data-testid="task-ended" data-task={f.task.id} title={f.task.title}
              style:left={`${f.x}px`} style:top={`${f.y}px`} style:width={`${f.width}px`} onclick={() => onPick(f.task)}><TaskMark state="finished" size={13} /><span>{f.task.title}</span></button>
          {/each}
        {/each}
        {#if !named && groups[0]}<div class="foot" style:top={`${layout.height + 6}px`}><FinishedFold group={groups[0]} unfolded={isUnfolded(groups[0])} {onFold} /></div>{/if}
      </div>
    {/if}
  </div>
</div>

<style>
  .room { position: relative; flex: 1; min-height: 0; }
  .scroll { position: absolute; inset: 0; overflow: auto; }
  .canvas { position: relative; }
  .band { position: absolute; left: 0; right: 0; }
  .band.named { border-bottom: 1px solid var(--border); }
  .label { position: absolute; left: 16px; top: 9px; width: 112px; font-size: 0.86em; line-height: 1.25; color: var(--text-muted); }
  h3 { margin: 0; font-size: 1.14em; font-weight: 650; color: var(--text-primary); overflow-wrap: anywhere; }
  .label p { margin: 0; }
  .foot { position: absolute; left: 16px; }

  .lines { position: absolute; left: 0; top: 0; pointer-events: none; }
  .lines > path { fill: none; stroke: var(--text-primary); stroke-width: 1.8; }
  .lines > path[data-kind='files'] { stroke: var(--plan-reserved); stroke-width: 1.6; stroke-dasharray: 5 4; }
  .lines > path.holds { stroke: var(--plan-trouble); stroke-width: 2.8; }
  .lines > path.off { opacity: 0.13; }
  .lines circle { fill: var(--surface-base); stroke: var(--plan-reserved); stroke-width: 1.5; }

  .box {
    position: absolute; z-index: 1; display: flex; align-items: flex-start; gap: 7px; padding: 5px 8px; border: 1px solid var(--border-strong); border-radius: 7px;
    background: var(--surface-raised); color: var(--text-primary); font: inherit; font-size: 0.88em; line-height: 1.28; text-align: left; cursor: pointer;
  }
  .box:hover { background: var(--surface-hover); }
  .box > :global(svg) { margin-top: 1px; }
  .box[data-state='running'] { border-color: var(--plan-work); }
  .box[data-state='needs-you'] { border-color: var(--plan-need); background: color-mix(in srgb, var(--plan-need) 14%, var(--surface-base)); }
  .box[data-state='ready'] { border-color: var(--text-primary); }
  .box[data-state='landing'], .box[data-state='finished'] { border-color: var(--intent-success); }
  .box.holds { border-color: var(--plan-trouble); box-shadow: 0 0 0 1px var(--plan-trouble); }
  .box[aria-current='true'] { outline: 2px solid var(--accent); outline-offset: 1px; }
  .dim { opacity: 0.25; }
  .tx { flex: 1; min-width: 0; }
  .title, .line { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; line-clamp: 2; overflow: hidden; overflow-wrap: anywhere; }
  .line { margin-top: 2px; font-size: 0.94em; color: var(--text-muted); }
  [data-rich='1'] .line { -webkit-line-clamp: 1; line-clamp: 1; }
  [data-rich='2'] .box, [data-rich='3'] .box { padding: 8px 10px; font-size: 0.95em; }
  .more { flex: none; font-size: 0.92em; font-weight: 650; color: var(--tx-trouble); white-space: nowrap; }

  .ended {
    position: absolute; display: flex; align-items: center; gap: 6px; height: 23px; padding: 0 4px; border: 0; border-radius: 4px; background: none;
    color: var(--text-muted); font: inherit; font-size: 0.88em; text-align: left; white-space: nowrap; cursor: pointer;
  }
  :global([data-input-mode='touch']) .ended { height: 44px; }
  .ended span { overflow: hidden; text-overflow: ellipsis; }
  .ended:hover, .ended[aria-current='true'] { background: var(--surface-hover); color: var(--text-primary); }
</style>
