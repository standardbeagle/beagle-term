<script lang="ts">
  /**
   * A page to read, wherever one is shown: a frame surface's, a notice's, a self-contained HTML file's, on the desktop and on
   * the phone. It fetches a large page from its host, and gives a whole document (a report, a design) what a reader needs:
   * find, text size, the whole window, and a copy saved. A small piece of a page drawn as part of the panel gets none of that.
   *
   * No address is involved: the page is a sandboxed frame's own text (SurfaceFrame).
   */
  import { tick, untrack, type Snippet } from 'svelte';
  import type { PageProgress, PageResult } from '$lib/stores/pages';
  import type { OpenPageLink } from './page-links';
  import SurfaceFrame, { isDocument } from './SurfaceFrame.svelte';
  import { pagePlaces, TEXT_SIZES } from './page-places';
  import { pageHeading } from './page-heading';

  interface Props {
    title: string;
    /** The page, when it came with what shows it. */
    html?: string | null;
    /** Names the page `load` fetches; another name is another page. */
    pageKey?: string | null;
    load?: (onProgress: PageProgress) => Promise<PageResult>;
    data?: Record<string, unknown>;
    onaction?: (actionId: string, values: Record<string, unknown> | undefined) => Promise<string | null>;
    place?: string;
    /** Saves a copy; without it there is no Save. */
    save?: (html: string, name: string) => Promise<unknown> | void;
    /** Opens a link the user followed, where that is not done the window's way (the phone). */
    openLink?: OpenPageLink;
    /** Fills the box it is in and scrolls the page there, instead of being as high as its page in a box that scrolls. */
    fill?: boolean;
    /** Told the page's own first heading, so that its holder need not say the same title once more. */
    onheading?: (heading: string | null) => void;
    /** Shown in the whole window from the start (the phone); `onback` is told when the user goes back. */
    onback?: () => void;
    /** What is asked about the page, under it in the whole window. */
    below?: Snippet;
  }

  let { title, html = null, pageKey = null, load, data, onaction, place, save, openLink, fill = false, onheading, onback, below }: Props = $props();

  let fetched = $state.raw<{ key: string; html: string } | null>(null);
  let progress = $state(0);
  let failed = $state<string | null>(null);
  let attempt = $state(0);
  /** The key there turned out to be no page for. */
  let none = $state<string | null>(null);

  $effect(() => {
    const key = pageKey;
    void attempt;
    if (html !== null || !key || !load) return;
    let live = true;
    failed = null;
    progress = 0;
    const fetchIt = untrack(() => load);
    void fetchIt((received, bytes) => { if (live) progress = received / bytes; }).then((r) => {
      if (!live) return;
      if ('html' in r) fetched = { key, html: r.html };
      else if ('error' in r) failed = r.error;
      else none = key;
    });
    return () => { live = false; };
  });

  /** A page being replaced stays up until the next one is here. */
  const shown = $derived(html ?? fetched?.html ?? null);
  const waiting = $derived(html === null && !!pageKey && fetched?.key !== pageKey && none !== pageKey && !failed);
  const whole = $derived(shown !== null && isDocument(shown));
  $effect(() => {
    if (!onheading) return;
    const heading = shown === null ? null : pageHeading(shown);
    untrack(() => onheading(heading));
  });

  let root = $state<HTMLElement | null>(null);
  let frame = $state<ReturnType<typeof SurfaceFrame> | null>(null);
  let field = $state<HTMLInputElement | null>(null);
  let full = $state(false);
  let back = $state<HTMLButtonElement | null>(null);
  /** What had the focus before the page took the whole phone. */
  let opener: HTMLElement | null = null;
  let finding = $state(false);
  let text = $state('');
  let found = $state(true);
  let size = $state(pagePlaces.textSize);

  function setFull(on: boolean) {
    if (!root || on === full) return;
    full = on;
    // The top layer, over every panel whatever holds this one. The frame stays where it is in the page, so it is not loaded again.
    if (on) {
      root.setAttribute('popover', 'manual');
      root.showPopover?.();
    } else {
      root.hidePopover?.();
      root.removeAttribute('popover');
      if (onback) {
        opener?.focus();
        onback();
      }
    }
  }

  // Another box scrolls the page now: the reader stays where they were in it.
  $effect(() => {
    void full;
    untrack(() => frame?.reseat());
  });

  function setSize(step: number) {
    size = TEXT_SIZES[Math.max(0, Math.min(TEXT_SIZES.length - 1, TEXT_SIZES.indexOf(size) + step))];
    pagePlaces.textSize = size;
  }

  function openFind() {
    finding = true;
    queueMicrotask(() => { field?.focus(); field?.select(); });
  }

  function closeFind() {
    finding = false;
    frame?.focus();
  }

  function onkeydown(e: KeyboardEvent) {
    if (!whole && !full) return;
    if (whole && (e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === 'f') openFind();
    else if (e.key === 'Escape' && finding && e.target === field) closeFind();
    else if (e.key === 'Escape' && full) setFull(false);
    else return;
    e.preventDefault();
    e.stopPropagation();
  }

  // Open from the start where going back leaves it.
  $effect(() => {
    if (!root || !untrack(() => onback)) return;
    untrack(() => {
      opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
      setFull(true);
    });
    void tick().then(() => back?.focus());
  });

  const fileName = () => `${title.replace(/[\\/:*?"<>|\p{Cc}\s]+/gu, ' ').trim().slice(0, 80) || 'page'}.html`;
</script>

<!-- The keys work wherever the focus is in here; the page itself tells its own (SurfaceFrame, onkey). -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="reader" class:whole class:full class:fill={fill || full} data-testid="page-reader" bind:this={root} {onkeydown}
  role={full ? 'dialog' : undefined} aria-modal={full || undefined} aria-label={full ? title : undefined}>
  {#if whole || full}
    <div class="bar" class:finding role="toolbar" aria-label="Page" data-answers-nothing>
      {#if full}<span class="title">{title}</span>{/if}
      {#if !whole}
        <!-- Nothing to read yet: only the way back. -->
      {:else if finding}
        <input bind:this={field} bind:value={text} type="search" aria-label="Find in page" placeholder="Find in page" data-testid="page-find"
          oninput={() => { found = true; frame?.find(text, false, true); }}
          onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); frame?.find(text, e.shiftKey); } }} />
        {#if text && !found}<span class="none" role="status">Not found</span>{/if}
        <button type="button" onclick={() => frame?.find(text, true)} aria-label="Previous" title="Previous (Shift+Enter)" disabled={!text}>↑</button>
        <button type="button" onclick={() => frame?.find(text)} aria-label="Next" title="Next (Enter)" disabled={!text}>↓</button>
        <button type="button" onclick={closeFind}>Done</button>
      {:else}
        <button type="button" onclick={openFind} title="Find in page (Ctrl+F)">Find</button>
      {/if}
      <span class="grow"></span>
      {#if whole}
      <button type="button" onclick={() => setSize(-1)} disabled={size === TEXT_SIZES[0]} aria-label="Smaller text" title="Smaller text">A−</button>
      <button type="button" onclick={() => setSize(1)} disabled={size === TEXT_SIZES.at(-1)} aria-label="Larger text" title="Larger text">A+</button>
      {/if}
      {#if whole && save}
        <button type="button" onclick={() => void save(shown!, fileName())} title="Save a copy of this page as a file, to print or send">Save</button>
      {/if}
      <button type="button" class="size" bind:this={back} aria-pressed={full} onclick={() => setFull(!full)} data-testid="page-full"
        title={full ? 'Back to the panel (Esc)' : 'Use the whole window'}>{full ? 'Back' : 'Full size'}</button>
    </div>
  {/if}
  {#if failed}
    <div class="note" role="alert">{failed} <button type="button" onclick={() => (attempt += 1)}>Try again</button></div>
  {:else if waiting}
    <div class="note" role="status">Loading the page…{#if progress}{' '}{Math.round(progress * 100)}%{/if}</div>
  {/if}
  {#if shown !== null}
    <div class="room" data-testid="page-room">
    <SurfaceFrame bind:this={frame} html={shown} {title} {data} {onaction} {place} textSize={whole ? size : 1}
      {openLink}
      onfound={(f) => (found = f)}
      onkey={(key) => { if (key === 'find') openFind(); else if (full) setFull(false); }} />
    </div>
  {/if}
  {#if below && full}<div class="below" role="group" aria-label="Your answer" data-testid="page-below">{@render below()}</div>{/if}
</div>

<style>
  .reader {
    display: flex;
    flex-direction: column;
    min-width: 0;
    min-height: 0;
    flex: none;
  }
  .reader.fill {
    flex: 1 1 0;
  }
  /* The one box that scrolls the page, where the reader fills a box of its own. */
  .reader.fill > .room {
    flex: 1 1 0;
    min-height: 0;
    overflow: hidden auto;
    overscroll-behavior: contain;
  }
  /* Its tools stay in reach while the panel scrolls the page. */
  .reader:not(.fill) > .bar {
    position: sticky;
    top: var(--page-bar-top, 0px);
    z-index: 1;
    background: var(--bg-primary);
  }
  .reader.full {
    position: fixed;
    inset: 0;
    box-sizing: border-box;
    width: 100vw;
    height: 100dvh;
    max-width: none;
    max-height: none;
    margin: 0;
    padding: env(safe-area-inset-top) env(safe-area-inset-right) env(safe-area-inset-bottom) env(safe-area-inset-left);
    border: none;
    overflow: hidden;
    background: var(--bg-primary);
    color: var(--fg-primary);
  }
  .bar {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px;
    padding: 3px 4px;
    border-bottom: 1px solid var(--border-color);
  }
  /* The page keeps most of the screen; a long list of choices scrolls in its own part. */
  .below {
    flex: none;
    /* The answer's parts keep the distance they have in the inbox item. */
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    align-content: start;
    gap: 8px;
    max-height: 45%;
    overflow-y: auto;
    overscroll-behavior: contain;
    padding: 10px 14px;
    border-top: 1px solid var(--border-color);
  }
  .title {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-weight: 600;
    padding: 0 6px;
  }
  .grow {
    flex: 1;
  }
  /* One line on a phone too: the title gives way. The find field needs a line of its own there. */
  .full .bar:not(.finding) {
    flex-wrap: nowrap;
  }
  .full .bar:not(.finding) .title {
    flex: 1 1 0;
  }
  .full .bar:not(.finding) .grow {
    flex: none;
  }
  .bar button {
    flex: none;
  }
  .none,
  .note {
    color: var(--fg-muted);
  }
  .note {
    padding: 8px;
  }
  input {
    min-width: 0;
    flex: 0 1 220px;
    padding: 2px 6px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font: inherit;
  }
  button {
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 8px;
    font: inherit;
    cursor: pointer;
  }
  button:disabled {
    opacity: 0.5;
    cursor: default;
  }
  button:focus-visible,
  input:focus-visible {
    outline: 1px solid var(--accent);
    outline-offset: 1px;
  }
  @media (pointer: coarse) {
    button,
    input {
      min-height: 44px;
      min-width: 44px;
      font-size: calc(16 * var(--px));
    }
  }
</style>
