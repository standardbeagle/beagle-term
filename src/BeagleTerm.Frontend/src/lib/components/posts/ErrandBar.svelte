<script lang="ts">
  /**
   * What only the user can do at a place outside BeagleTerm, while others wait for it: one line in a fixed place above everything, in the
   * window (a row of `ActionBar`) and on the phone (under its header). It says what waits and since when, with one button to the place.
   * Several are one line with their count, which opens the list. It stays until the thing is done or put off, however often it was
   * seen; one that failed or ran out says so until it is put away. Which posts those are: `errandsUp`.
   */
  import { noticeHeadline, type Post } from '$lib/stores/post-model';
  import { errandWhen } from '$lib/utils/errand-words';
  import ErrandActs from './ErrandActs.svelte';
  import SnoozeControl from './SnoozeControl.svelte';

  interface Props {
    errands: readonly Post[];
    now: number;
    /** Each resolves to a refusal in words, or null. */
    open: (p: Post, url: string) => Promise<string | null>;
    done: (p: Post) => Promise<string | null>;
    dismiss: (p: Post) => Promise<string | null>;
    snooze: (p: Post, until: number | null) => Promise<string | null>;
    /** On the phone: finger-sized, and what does not fit beside the way there is folded. */
    touch?: boolean;
  }

  let { errands, now, open, done, dismiss, snooze, touch = false }: Props = $props();

  const id = $props.id();
  let listed = $state(false);
  let unfolded = $state<string | null>(null);
  let refused = $state<Record<string, string>>({});

  const many = $derived(errands.length > 1);
  const ended = $derived(errands.filter((p) => p.errand?.state !== 'waiting').length);
  const count = $derived.by(() => {
    const waiting = errands.length - ended;
    const parts = [
      ...(waiting ? [`${waiting} ${waiting === 1 ? 'thing waits' : 'things wait'} for you`] : []),
      ...(ended ? [`${ended} ended without you`] : [])
    ];
    return parts.join(', ');
  });

  function told(p: Post) {
    return (message: string | null) => {
      const { [p.id]: _, ...rest } = refused;
      refused = message ? { ...rest, [p.id]: message } : rest;
    };
  }
</script>

{#snippet acts(p: Post)}
  {#if p.errand?.state === 'waiting'}
    <ErrandActs errand={p.errand} only="done" {touch} open={(url) => open(p, url)} done={() => done(p)} onerror={told(p)} />
    {#if p.snoozable}
      <SnoozeControl {touch} until={p.snoozedUntil} snooze={(until) => void snooze(p, until).then(told(p))} />
    {/if}
  {:else}
    <button type="button" class="plain" class:touch data-testid="errand-dismiss" onclick={() => void dismiss(p).then(told(p))}>Dismiss</button>
  {/if}
{/snippet}

{#snippet line(p: Post)}
  <span class="mark" aria-hidden="true">{p.errand?.state === 'waiting' ? '●' : '!'}</span>
  {#if touch}
    <button type="button" class="what fold" aria-expanded={unfolded === p.id} aria-controls="{id}-{p.id}" data-testid="errand-unfold"
      onclick={() => (unfolded = unfolded === p.id ? null : p.id)}>
      <span class="title" class:whole={unfolded === p.id}>{noticeHeadline(p)}</span>
      <span class="when">{errandWhen(p, now)}</span>
    </button>
  {:else}
    <span class="what">
      <span class="title" title={noticeHeadline(p)}>{noticeHeadline(p)}</span>
      <span class="when">{errandWhen(p, now)}</span>
    </span>
  {/if}
  {#if p.errand}<ErrandActs errand={p.errand} only="open" {touch} open={(url) => open(p, url)} done={() => done(p)} onerror={told(p)} />{/if}
  {#if !touch}{@render acts(p)}
  {:else if unfolded === p.id}<div class="more" id="{id}-{p.id}">{@render acts(p)}</div>{/if}
  {#if refused[p.id]}<span class="refused" role="alert" data-testid="errand-refused">{refused[p.id]}</span>{/if}
{/snippet}

<!-- Always there: a region that comes with its words is often not read out. -->
<span class="visually-hidden" role="status">{errands.length === 0 ? '' : many ? count : `Waits for you: ${noticeHeadline(errands[0])}`}</span>
{#if errands.length}
  <section class="errands" class:touch aria-label="Waits for you" data-testid="errand-bar" data-count={errands.length}>
    {#if many}
      <div class="line" class:ended={ended === errands.length}>
        <span class="mark" aria-hidden="true">{ended === errands.length ? '!' : '●'}</span>
        <span class="what">
          <span class="title" data-testid="errand-count">{count}</span>
          <span class="when">{errandWhen(errands[0], now)}</span>
        </span>
        <button type="button" class="plain" class:touch aria-expanded={listed} aria-controls="{id}-list" data-testid="errand-list-toggle"
          onclick={() => (listed = !listed)}>{listed ? 'Hide' : 'Show'}</button>
      </div>
      {#if listed}
        <ul id="{id}-list" data-testid="errand-list">
          {#each errands as p (p.id)}
            <li class="line" class:ended={p.errand?.state !== 'waiting'} data-testid="errand" data-state={p.errand?.state}>{@render line(p)}</li>
          {/each}
        </ul>
      {/if}
    {:else}
      <div class="line" class:ended={errands[0].errand?.state !== 'waiting'} data-testid="errand" data-state={errands[0].errand?.state}>
        {@render line(errands[0])}
      </div>
    {/if}
  </section>
{/if}

<style>
  .errands {
    flex: none;
    min-width: 0;
    color: var(--text-primary);
    font-size: var(--fs-meta, 0.85em);
  }
  .errands.touch {
    max-height: 50vh;
    overflow-y: auto;
    border-bottom: 1px solid var(--border);
    font-size: calc(15 * var(--px, 1px));
  }
  .line {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px 8px;
    min-width: 0;
    padding: 4px 10px;
    background: color-mix(in srgb, var(--intent-warning) 12%, var(--surface-raised));
  }
  .touch .line {
    padding: 6px calc(12px + env(safe-area-inset-right)) 6px calc(16px + env(safe-area-inset-left));
  }
  .line.ended {
    background: color-mix(in srgb, var(--intent-error) 12%, var(--surface-raised));
  }
  .mark {
    flex: none;
    width: 1em;
    text-align: center;
    font-weight: 700;
    color: var(--intent-warning);
  }
  .ended .mark {
    color: var(--intent-error);
  }
  .what {
    /* Room for some of its words, or the buttons go to a line of their own. */
    flex: 1 1 12em;
    display: flex;
    align-items: baseline;
    gap: 8px;
    min-width: 0;
  }
  .title {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
  }
  .title.whole {
    white-space: normal;
    overflow-wrap: anywhere;
  }
  .when {
    flex: none;
    max-width: 100%;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }
  .touch .what {
    flex-basis: 8em;
    flex-direction: column;
    align-items: stretch;
    gap: 0;
  }
  .touch .when {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: calc(13 * var(--px, 1px));
  }
  .fold {
    min-height: 44px;
    justify-content: center;
    padding: 0;
    border: none;
    background: transparent;
    color: inherit;
    font: inherit;
    text-align: left;
  }
  .more {
    flex: 1 0 100%;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
  }
  ul {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  li {
    border-top: 1px solid var(--border);
  }
  .plain {
    padding: 2px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    cursor: pointer;
  }
  .plain.touch {
    min-height: 44px;
    padding: 4px 14px;
    border-radius: 10px;
  }
  .plain:focus-visible,
  .fold:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
  .refused {
    flex: 1 0 100%;
    color: var(--intent-error);
  }
</style>
