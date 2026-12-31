<script lang="ts" module>
  /** What each open find bar found. The browser has one list of coloured places for the page, and two chats can be on screen. */
  const marked = new Map<object, { all: Range[]; current?: Range }>();

  /** Colours what was found. Without the browser's support for it, being scrolled there has to do. */
  function paint() {
    if (typeof Highlight === 'undefined' || !CSS.highlights) return;
    const bars = [...marked.values()];
    CSS.highlights.set('chat-find', new Highlight(...bars.flatMap((b) => b.all)));
    CSS.highlights.set('chat-find-current', new Highlight(...bars.flatMap((b) => b.current ?? [])));
  }
</script>

<script lang="ts">
  /**
   * The find bar of a chat (Ctrl+F). It searches the whole transcript, folded work too: going to a place opens the folds
   * around it, and going on folds them again.
   */
  import { onMount, tick, untrack } from 'svelte';
  import { findInChat, rangesIn, type FindEntry } from '$lib/utils/chat-find';
  import { scrollersAround } from '$lib/utils/scrollers';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import type { TranscriptItem } from '$lib/stores/chat-turn-fold';

  interface Props {
    session: AiChatSession;
    items: TranscriptItem[];
    /** The scrolling transcript. */
    view: HTMLElement;
    query: string;
    /** Scrolls the transcript there, and does not follow its end unless that is the end. */
    scrollTo: (top: number) => void;
    onClose: () => void;
  }
  let { session, items, view, query = $bindable(), scrollTo, onClose }: Props = $props();

  let field: HTMLInputElement;
  const found = $derived(findInChat(items, query));

  /** The entry the user is at, and which of the places in it. */
  let atId = $state<string | null>(null);
  let place = 0;
  const at = $derived(found.findIndex((e) => e.id === atId));

  /** Folds this search opened. */
  let opened: string[] = [];

  const elementOf = (id: string) => view.querySelector<HTMLElement>(`[data-entry="${CSS.escape(id)}"]`);

  const me = {};
  function mark(all: Range[], current?: Range) {
    if (all.length > 0) marked.set(me, { all, current });
    else marked.delete(me);
    paint();
  }

  let shows = 0;

  /** Goes to an entry: its first place, or its last when the user comes from below. */
  async function show(entry: FindEntry | undefined, last = false) {
    const mine = ++shows;
    const keep = entry?.opens ?? [];
    for (const key of opened) if (!keep.includes(key) && session.isFoldOpen(key)) session.toggleFold(key);
    opened = opened.filter((key) => keep.includes(key));
    atId = entry?.id ?? null;
    if (!entry) { mark([]); return; }
    for (const key of keep) if (!session.isFoldOpen(key)) { session.toggleFold(key); opened.push(key); }
    await tick();
    if (mine !== shows) return;
    const element = elementOf(entry.id);
    if (!element) return;
    let ranges = rangesIn(element, query);
    if (ranges.length === 0) {
      // Its text is not in the page as it was written (a formula, a table): the whole entry is the place.
      const whole = document.createRange();
      whole.selectNodeContents(element);
      ranges = [whole];
    }
    place = last ? ranges.length - 1 : 0;
    goTo(ranges);
  }

  function goTo(ranges: Range[]) {
    const range = ranges[place];
    mark(ranges, range);
    // A long output scrolls by itself: there first, or the transcript goes to where the place would be.
    for (const inner of scrollersAround(range.startContainer.parentElement, view)) {
      const place = range.getBoundingClientRect(), box = inner.getBoundingClientRect();
      if (place.top < box.top || place.bottom > box.bottom) inner.scrollTop += place.top - box.top - inner.clientHeight / 3;
    }
    const box = range.getBoundingClientRect();
    const frame = view.getBoundingClientRect();
    if (box.top < frame.top + 8 || box.bottom > frame.bottom - 8) scrollTo(view.scrollTop + box.top - frame.top - view.clientHeight / 3);
  }

  export function step(back: boolean) {
    if (found.length === 0) return;
    const element = at >= 0 ? elementOf(found[at].id) : null;
    const ranges = element ? rangesIn(element, query) : [];
    const next = place + (back ? -1 : 1);
    if (next >= 0 && next < ranges.length) {
      place = next;
      goTo(ranges);
      return;
    }
    const to = at < 0 ? (back ? found.length - 1 : 0) : (at + (back ? -1 : 1) + found.length) % found.length;
    void show(found[to], back);
  }

  /** What was typed changed: the first place from where the reader is on, else the last one before. */
  function search() {
    const top = view.getBoundingClientRect().top;
    const here = new Map([...view.querySelectorAll<HTMLElement>('[data-entry]')].map((e) => [e.dataset.entry!, e]));
    let below = false;
    const from = new Set<string>();
    for (const [id, e] of here) if ((below ||= e.getBoundingClientRect().bottom > top)) from.add(id);
    // An entry inside a fold is not in the page: the folds around it say where it is.
    const fromHere = (e: FindEntry) => [e.id, ...e.opens].some((id) => from.has(id) || from.has('fold:' + id));
    void show(found.find(fromHere) ?? found.at(-1));
  }

  export function focus() {
    field.focus();
    field.select();
  }

  onMount(() => {
    focus();
    if (untrack(() => query)) search();
    return () => mark([]);
  });

  function onKeydown(event: KeyboardEvent) {
    // The chat's own keys (Ctrl+C clears or ends, Escape stops) are not for this field.
    event.stopPropagation();
    if (event.isComposing) return;
    if (event.key === 'Escape') { event.preventDefault(); onClose(); }
    else if (event.key === 'Enter') { event.preventDefault(); step(event.shiftKey); }
    else if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'f') { event.preventDefault(); focus(); }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div class="chat-find" role="search" aria-label="Find in this chat" data-testid="chat-find" onkeydown={onKeydown}>
  <input bind:this={field} bind:value={query} oninput={search} type="text" aria-label="Find in this chat" placeholder="Find in this chat" />
  <span class="count" role="status" data-testid="chat-find-count"
    title="Messages, thoughts and tool calls that hold it">{query.trim() ? (found.length ? `${at + 1} of ${found.length}` : 'Not found') : ''}</span>
  <button type="button" onclick={() => step(true)} disabled={!found.length} aria-label="Previous" title="Previous (Shift+Enter)">↑</button>
  <button type="button" onclick={() => step(false)} disabled={!found.length} aria-label="Next" title="Next (Enter)">↓</button>
  <button type="button" data-panel-close onclick={onClose} aria-label="Close find" title="Close (Escape)">✕</button>
</div>

<style>
  .chat-find {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: 4px var(--spacing-md);
    background: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
  }
  input {
    flex: 1;
    min-width: 0;
    max-width: 24rem;
    font: inherit;
    font-size: 0.85rem;
    padding: 3px 8px;
    color: var(--fg-primary);
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
  }
  .count {
    min-width: 5.5em;
    font-size: 0.8rem;
    color: var(--text-muted);
    white-space: nowrap;
  }
  button {
    font: inherit;
    padding: 2px 8px;
    color: var(--text-primary);
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }

  :global(::highlight(chat-find)) { background-color: color-mix(in srgb, var(--intent-warning) 30%, transparent); }
  :global(::highlight(chat-find-current)) { background-color: var(--intent-warning); color: var(--bg-primary); }
</style>
