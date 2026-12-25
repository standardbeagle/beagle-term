<script lang="ts">
  /**
   * The frame of a planning page: its title, what is at the right of it, the X, the line of sources with their age, the
   * page, and a detail beside it. The keyboard starts on the title. Escape closes the detail (PlanDetail), then the page.
   *
   * A page lays itself out by the width it has: `@container plan-page (max-width: …)`. A detail takes its room from the page
   * where the frame is wide, and lies over it where it is not. The classes for rows, buttons and words below are the pages'.
   */
  import { onMount, type Snippet } from 'svelte';
  import { leavePlan } from '$lib/stores/plan-leave';
  import type { PlanSource } from '$lib/utils/project-plan';

  interface Props {
    title: string;
    /** `projectPlanStore.sources(now)`. */
    sources?: PlanSource[];
    /** At the right of the title: a PlanSwitch, a button. */
    actions?: Snippet;
    /** The way to the page this one was opened from. */
    back?: { label: string; go: () => void };
    /** "Read again" at the end of the sources. */
    onRefresh?: () => Promise<void> | void;
    /** A PlanDetail; undefined while none is open. */
    detail?: Snippet;
    onClose?: () => void;
    children: Snippet;
  }
  let { title, sources = [], actions, back, onRefresh, detail, onClose = () => void leavePlan(), children }: Props = $props();

  const SOURCE_STATE: Record<PlanSource['state'], string> = { ok: '', old: 'Old: ', off: 'Not there: ', error: 'Problem: ' };
  /** A text that starts its own sentence gets a colon before it. Not in the markup: Svelte reads `{/` as a closing block. */
  const colonBefore = (text: string) => (/^\p{Lu}/u.test(text) ? ':' : '');
  let heading: HTMLHeadingElement;
  let frame: HTMLElement;
  let reading = $state(false);
  let destroyed = false;

  /** Not `disabled` while it reads: that would take the keyboard off the button, back to the start of the window. */
  async function readAgain() {
    if (reading) return;
    reading = true;
    try { await onRefresh?.(); } finally { if (!destroyed) reading = false; }
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.defaultPrevented || detail) return;
    // Another part of the window has the keyboard: its Escape is not the page's.
    if (e.target !== document.body && !frame.contains(e.target as Node)) return;
    e.preventDefault();
    onClose();
  }

  onMount(() => {
    heading.focus({ preventScroll: true });
    return () => { destroyed = true; };
  });
</script>

<svelte:window onkeydown={onKeydown} />

<section class="plan" class:with-detail={!!detail} aria-label={title} data-testid="plan-frame" bind:this={frame}>
  <header class="head">
    {#if back}<button type="button" class="plan-btn back" onclick={back.go}>{back.label}</button>{/if}
    <h2 class="title" tabindex="-1" bind:this={heading}>{title}</h2>
    {#if actions}<div class="actions">{@render actions()}</div>{/if}
    <button type="button" class="x" aria-label="Close" title="Close (Esc)" data-panel-close onclick={onClose}>×</button>
  </header>
  {#if sources.length > 0}
    <ul class="sources" aria-label="Where this comes from">
      {#each sources as s (s.id)}
        <li data-state={s.state}><i class="mark" aria-hidden="true"></i><span><span class="plan-sr">{SOURCE_STATE[s.state]}</span>{s.label}{colonBefore(s.text)} {s.text}</span></li>
      {/each}
      {#if onRefresh}<li><button type="button" class="plan-link" aria-disabled={reading} onclick={readAgain}>{reading ? 'Reading' : 'Read again'}</button></li>{/if}
    </ul>
  {/if}
  <div class="body">
    <div class="page">{@render children()}</div>
    {#if detail}{@render detail()}{/if}
  </div>
</section>

<style>
  .plan {
    container: plan / inline-size;
    position: absolute;
    inset: 0;
    z-index: 5;
    display: flex;
    flex-direction: column;
    min-width: 0;
    background: var(--surface-base);
    color: var(--text-primary);
    font-family: var(--font-ui);
    font-size: var(--font-size);
    line-height: 1.4;
  }

  .head { display: flex; align-items: center; gap: 12px; padding: 10px 18px; border-bottom: 1px solid var(--border); }
  .title { margin: 0; margin-right: auto; min-width: 0; font-size: 1.22em; font-weight: 650; overflow-wrap: anywhere; }
  .title:focus { outline: none; }
  .actions { display: flex; gap: 8px; align-items: center; }
  .back { flex: none; }
  .x, .plan :global(.plan-x) {
    flex: none; width: 30px; height: 30px; padding: 0; display: grid; place-items: center;
    border: 1px solid var(--border-strong); border-radius: 6px; background: none; color: inherit; font: inherit; font-size: 1.2em; line-height: 1; cursor: pointer;
  }
  .x:hover, .plan :global(.plan-x:hover) { background: var(--surface-hover); }

  .sources {
    display: flex; flex-wrap: wrap; align-items: center; gap: 4px 16px; margin: 0; padding: 7px 18px; list-style: none;
    font-size: 0.84em; color: var(--text-muted); background: var(--surface-raised); border-bottom: 1px solid var(--border);
  }
  .sources li { display: inline-flex; align-items: center; gap: 6px; }
  .mark { flex: none; width: 8px; height: 8px; border-radius: 50%; background: var(--intent-success); }
  [data-state='old'] .mark { background: var(--plan-need); border-radius: 1px; }
  [data-state='off'] .mark { background: none; border: 1.5px solid var(--plan-off); }
  [data-state='error'] .mark { background: var(--plan-trouble); border-radius: 1px; transform: rotate(45deg); }
  li:not([data-state]) .mark { display: none; }

  .body { position: relative; flex: 1; min-height: 0; display: flex; }
  .page { container: plan-page / inline-size; flex: 1; min-width: 0; overflow: auto; padding: 14px 18px 28px; }

  /* ---- what the pages share ---- */
  .plan :global(:focus-visible) { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .plan :global(.plan-sr) { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
  .plan :global(.plan-btn) {
    min-height: 28px; padding: 4px 11px; border: 1px solid var(--border-strong); border-radius: 6px; background: none; color: inherit; font: inherit; white-space: nowrap; cursor: pointer;
  }
  .plan :global(.plan-btn:hover:not(:disabled)) { background: var(--surface-hover); }
  .plan :global(.plan-btn:disabled) { color: var(--text-subtle); border-color: var(--border); cursor: default; }
  .plan :global(.plan-btn.primary) { background: var(--accent); border-color: var(--accent); color: var(--on-accent); font-weight: 650; }
  .plan :global(.plan-btn.primary:hover:not(:disabled)) { background: var(--accent-hover); }
  .plan :global(.plan-btn.primary:disabled) { background: var(--surface-hover); border-color: var(--border-strong); color: var(--text-muted); }
  .plan :global(.plan-link) { padding: 0; border: 0; background: none; color: var(--text-primary); font: inherit; text-align: left; text-decoration: underline; cursor: pointer; }
  .plan :global(.plan-link:disabled), .plan :global(.plan-link[aria-disabled='true']) { color: var(--text-muted); text-decoration: none; cursor: default; }
  /* A whole row that opens something. */
  .plan :global(.plan-row) { width: 100%; min-height: 30px; padding: 3px 0; border: 0; border-radius: 4px; background: none; color: inherit; font: inherit; text-align: left; cursor: pointer; }
  .plan :global(.plan-row:hover) { background: var(--surface-hover); --text-muted: color-mix(in srgb, var(--text-primary) 82%, var(--surface-hover)); }
  .plan :global(.plan-row[aria-pressed='true']), .plan :global(.plan-row[aria-current='true']) {
    background: var(--surface-selected);
    /* The quiet text is 4.35:1 on that ground in the dark theme. */
    --text-muted: color-mix(in srgb, var(--text-primary) 82%, var(--surface-selected));
  }
  .plan :global([data-tone='need']) { color: var(--tx-needs); }
  .plan :global([data-tone='trouble']) { color: var(--tx-trouble); }
  .plan :global([data-tone='quiet']) { color: var(--text-muted); }

  :global([data-input-mode='touch']) .plan :global(.plan-btn) { min-height: 44px; padding-inline: 15px; }
  :global([data-input-mode='touch']) .plan :global(.plan-link) { min-width: 44px; min-height: 44px; }
  :global([data-input-mode='touch']) .plan :global(.plan-row) { min-height: 46px; }
  :global([data-input-mode='touch']) .x, :global([data-input-mode='touch']) .plan :global(.plan-x) { width: 44px; height: 44px; }

  @container plan (max-width: 700px) {
    .head { display: grid; grid-template-columns: auto minmax(0, 1fr) auto; gap: 8px; padding: 8px 12px; }
    .title { grid-row: 1; grid-column: 1 / 3; }
    .head:has(.back) .title { grid-column: 2; }
    .back { grid-row: 1; grid-column: 1; }
    .x { grid-row: 1; grid-column: 3; }
    .actions { grid-column: 1 / 4; flex-wrap: wrap; }
    .actions > :global(.plan-switch) { flex: 1; }
    .sources { padding: 7px 12px; gap: 3px 12px; }
    .page { padding: 12px 12px 24px; }
  }
</style>
