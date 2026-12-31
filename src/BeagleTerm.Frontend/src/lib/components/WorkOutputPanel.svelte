<script lang="ts">
  /**
   * The output of one PowerShell job, beside the dock and over the work area, clear of the command bar.
   * It opens from an item of the dock and closes in one press (X, Escape). Closing it ends nothing: Stop does.
   */
  import { count } from '$lib/utils/formats.svelte';
  import { onMount, untrack } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import type { WorkEntry } from '$lib/stores/work-items.svelte';
  import { backgroundJobs } from '$lib/stores/background-jobs.svelte';
  import { humanClock } from '$lib/stores/human-clock.svelte';
  import { itemLines, itemState, jobLine, WORK_KIND_LABEL } from '$lib/utils/work-items';
  import { projectFace } from '$lib/utils/project-face';
  import WorkGlyph from './WorkGlyph.svelte';

  interface Props {
    entry: Extract<WorkEntry, { source: 'job' }>;
    /** The dock's box: the panel stands beside it. */
    dock: () => DOMRect | undefined;
    onStop: () => void;
    onRemove: () => void;
    onClose: () => void;
  }

  let { entry, dock, onStop, onRemove, onClose }: Props = $props();

  const item = $derived(entry.item);
  const line = $derived(itemLines(item, 'mini'));
  const face = $derived(item.project ? projectFace(item.project) : null);
  /** By its own value: the item is made anew at every poll of the dock, which is no reason to read again. */
  const ref = $derived(item.ref);
  const job = $derived(backgroundJobs.outputOf(ref));
  $effect(() => humanClock.acquire());

  $effect(() => {
    const id = ref;
    return untrack(() => backgroundJobs.watch(id));
  });
  const refresh = () => backgroundJobs.refresh(ref);

  const GAP = 14;
  /** Room left under it for the command bar. */
  const FOOT = 70;
  const WIDTH = 620;
  /** Below this there is no room beside the dock: it takes the window's width, over the dock. */
  const LEAST = 300;
  let place = $state<{ left: number; top: number; width: number }>({ left: GAP, top: GAP, width: WIDTH });
  function measure() {
    const box = dock();
    const right = box ? box.left : window.innerWidth;
    const room = right - 2 * GAP;
    const width = room >= LEAST ? Math.min(WIDTH, room) : window.innerWidth - 2 * GAP;
    place = { width, left: room >= LEAST ? right - GAP - width : GAP, top: (box?.top ?? 0) + GAP };
  }

  let el = $state<HTMLElement | undefined>(undefined);
  let outputEl = $state<HTMLElement | undefined>(undefined);
  onMount(() => {
    measure();
    el?.focus({ preventScroll: true });
    window.addEventListener('resize', measure);
    return () => window.removeEventListener('resize', measure);
  });

  // The end is what one opens it for; someone who scrolled up to read is left where they are.
  let atEnd = true;
  $effect(() => {
    void job.output;
    if (atEnd && outputEl) outputEl.scrollTop = outputEl.scrollHeight;
  });
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div
  use:portal
  class="work-panel"
  class:project={!!face}
  data-testid="work-output"
  data-item={item.id}
  role="dialog"
  aria-label={`Output of ${line.about ? `${line.lead}, ${line.about}` : line.lead}`}
  tabindex="-1"
  style:left="{place.left}px"
  style:top="{place.top}px"
  style:width="{place.width}px"
  style:max-height="calc(100vh - {place.top + FOOT}px)"
  style:--project-color={face?.color ?? null}
  bind:this={el}
  onkeydown={(e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onClose(); } }}
>
  <header>
    <span class="face"><WorkGlyph kind={item.kind} agent={item.agent} /></span>
    <span class="who">
      <span class="lead">{line.lead}</span>
      <span class="about" title={item.commandLine}>{[line.about, WORK_KIND_LABEL[item.kind], itemState(item, humanClock.now)].filter(Boolean).join(' · ')}</span>
    </span>
    <button type="button" onclick={refresh} aria-label="Read the output again" title="Read the output again" data-testid="work-output-refresh">↻</button>
    {#if item.running}
      <button type="button" class="stop" onclick={onStop} data-testid="work-output-stop">Stop</button>
    {:else}
      <button type="button" onclick={onRemove} data-testid="work-output-remove">Remove</button>
    {/if}
    <button data-panel-close type="button" class="close" onclick={onClose} aria-label="Close the output" data-testid="work-output-close">✕</button>
  </header>
  <div class="output" bind:this={outputEl} data-testid="work-output-text"
    onscroll={() => { if (outputEl) atEnd = outputEl.scrollHeight - outputEl.scrollTop - outputEl.clientHeight < 24; }}>
    {#if job.error}<p class="note" data-testid="background-output-error">Could not read the job's output: {job.error}. Use ↻ to try again.</p>{/if}
    {#each job.output as value}<pre>{jobLine(value)}</pre>{/each}
    {#each job.warnings as text}<div class="warning">{text}</div>{/each}
    {#each job.errors as text}<div class="problem">{text}</div>{/each}
    {#if job.dropped > 0}
      <p class="note">Output limit reached: {count(job.dropped)} later {job.dropped === 1 ? 'entry was' : 'entries were'} discarded to bound memory.</p>
    {/if}
    {#if !job.error && job.output.length + job.errors.length + job.warnings.length === 0}
      <p class="note">{job.loading ? 'Reading the output…' : 'No output yet'}</p>
    {/if}
  </div>
</div>

<style>
  .work-panel {
    position: fixed;
    z-index: 900;
    display: flex;
    flex-direction: column;
    min-height: 160px;
    border: 1px solid var(--border-strong, var(--border-color));
    border-radius: 10px;
    background: var(--bg-primary);
    color: var(--text-primary);
    box-shadow: 0 12px 36px rgba(0, 0, 0, 0.35);
    overflow: hidden;
  }

  .work-panel:focus-visible { outline: 2px solid var(--accent, #4a9eff); outline-offset: -2px; }

  header {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 10px 12px;
    border-bottom: 1px solid var(--border-color);
    background: var(--bg-secondary);
  }

  .face {
    flex: none;
    width: 38px;
    height: 38px;
    box-sizing: border-box;
    border-radius: 10px;
    display: grid;
    place-items: center;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
  }

  .project .face {
    background: color-mix(in srgb, var(--project-color) 24%, var(--bg-primary));
    border-color: color-mix(in srgb, var(--project-color) 60%, transparent);
  }

  .who { flex: 1; min-width: 0; display: flex; flex-direction: column; }
  .lead { font-weight: 650; }
  .lead, .about { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .about { font-size: var(--fs-meta); color: var(--text-muted); font-variant-numeric: tabular-nums; }

  button {
    flex: none;
    min-width: 28px;
    height: 28px;
    padding: 0 10px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-primary);
    color: inherit;
    font: inherit;
    font-size: var(--fs-meta);
    cursor: pointer;
  }

  button:hover { background: var(--bg-hover, var(--bg-tertiary)); }
  button:focus-visible { outline: 2px solid var(--accent, #4a9eff); outline-offset: 1px; }
  .stop:hover { border-color: var(--st-error); }
  .close { padding: 0; }

  .output {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 10px 12px;
    background: var(--term-bg, var(--bg-primary));
    color: var(--term-fg, inherit);
    font-family: var(--font-mono, monospace);
    font-size: calc(12 * var(--px));
    line-height: 1.45;
  }

  .output pre { margin: 0; font: inherit; white-space: pre-wrap; overflow-wrap: anywhere; }
  .note { margin: 0 0 6px; opacity: 0.75; }
  .problem { color: var(--st-error); white-space: pre-wrap; }
  .warning { color: var(--intent-warning, inherit); white-space: pre-wrap; }
</style>
