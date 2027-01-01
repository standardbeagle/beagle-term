<script lang="ts" module>
  import { MAX_HREF, type PageLink } from './page-links';
  import { ownViewportUnits } from './page-room';
  import type { PressedKey } from './frame-focus';

  /**
   * The empty page a program's page is drawn in (public/frame.html: its policy, and what a page reaches the window through). The same one
   * in the window and on the phone; it gets the program's page over the load's own channel, never in its address.
   */
  export const FRAME_PAGE = '/frame.html';

  /**
   * A page is as high as its content and as wide as its frame: the box around the frame is the only one that scrolls. So a page that
   * fills "the window" is as high as what is in it, pictures and long lines keep to its width, and nothing in it is cut off. What the
   * page says itself about pictures and lines wins (`:where` has no weight).
   */
  const ROOM_STYLE = 'html,body{height:auto!important;min-height:0!important;max-height:none!important;overflow-y:visible!important}'
    + ':where(img,video,canvas,svg){max-width:100%}:where(img,video){height:auto}:where(pre){white-space:pre-wrap}:where(body){overflow-wrap:break-word}';
  const FRAME_STYLE = (scheme: string) => `html{color-scheme:${scheme};font:12px system-ui,sans-serif}`;
  /** A whole document keeps a browser's own defaults: it was written and looked at with them (a rem is 16px, light unless it says dark). */
  const DOCUMENT_STYLE = '::selection{background:#ffb000;color:#000}';

  export type Scheme = 'light' | 'dark';

  /** Whether the html is a page of its own (a report, a design) and not a piece of one drawn as part of the panel: what it begins with says. */
  export function isDocument(html: string): boolean {
    return /^\uFEFF?(?:\s|<!--[\s\S]*?-->|<\?xml[^>]*>)*<\s*(?:!doctype|html|head|title|meta|body)\b/i.test(html);
  }

  export function frameDocument(html: string, scheme: Scheme | 'light dark' = 'light dark'): string {
    return `<!doctype html><html><head><meta charset="utf-8"><style>${ROOM_STYLE}${isDocument(html) ? DOCUMENT_STYLE : FRAME_STYLE(scheme)}</style></head><body>${ownViewportUnits(html)}</body></html>`;
  }

  /**
   * Whether a page's next `html` can replace its body in place instead of reloading the frame. A reload restarts
   * the page — its scroll goes back to the top, it flashes, its height is measured again — and a program that
   * re-posts a status page every few seconds did that on every refresh. A page with no script has no state a
   * reload would reset, so its body is swapped. A script (or a document-level tag the body cannot take) reloads,
   * and the frame's scroll position is restored after.
   */
  export function swapsInPlace(html: string): boolean {
    return !isDocument(html) && !/<\s*(script|html|head|body|base)\b/i.test(html);
  }

  /** The tallest a frame is drawn, whatever it reports: what is under this is cut off. Several MB of text are 2,000,000 high; Chromium lays out some 33,000,000 of the screen's own pixels, of which a phone has three to one here. */
  export const MAX_FRAME_HEIGHT = 10_000_000;
  export const MIN_FRAME_HEIGHT = 40;

  /** The frame's height for the content height the page reported: exactly that, so nothing is cut off and nothing is empty under it. */
  export function nextFrameHeight(content: number): number {
    return Math.max(MIN_FRAME_HEIGHT, Math.min(MAX_FRAME_HEIGHT, Math.ceil(content)));
  }

  /** More than this many times in GROWTH_MS a page of one width grows no further until it has been quiet (frame.html stops one that follows its own frame). */
  export const MAX_GROWTHS = 40;
  export const GROWTH_MS = 4_000;

  /** The widest a page may ask for; its holder gives what there is. */
  export const MAX_PAGE_WIDTH = 4_000;

  /** How long it stands there that a key was lost, after the last one. */
  export const DROPPED_SHOWN_MS = 8_000;

  export const ACTION_ID = /^[A-Za-z0-9_.:-]{1,64}$/;
  export const MAX_VALUES_BYTES = 16 * 1024;
  /** Actions a page may raise: a burst of 5, then 2 a second. */
  export const ACTION_BURST = 5;
  export const ACTION_PER_SECOND = 2;

  /** A message from the frame, if it is one we take. */
  export function readFrameMessage(raw: unknown):
    | { type: 'action'; actionId: string; values: Record<string, unknown> | undefined }
    | { type: 'height'; height: number }
    | { type: 'width'; width: number }
    | { type: 'show'; top: number; height: number; start: boolean }
    | { type: 'here'; n: number }
    | { type: 'gone' | 'loaded' | 'focused' }
    | ({ type: 'dropped'; age: number } & PressedKey)
    | { type: 'letGo'; n: number }
    | { type: 'pressed'; age: number }
    | { type: 'found'; found: boolean }
    | ({ type: 'link' } & PageLink)
    | { type: 'key'; key: 'escape' | 'find' }
    | null {
    if (!raw || typeof raw !== 'object') return null;
    const m = raw as { beagle?: unknown; type?: unknown; actionId?: unknown; values?: unknown; height?: unknown; width?: unknown; start?: unknown; top?: unknown; found?: unknown; key?: unknown; n?: unknown; age?: unknown };
    if (m.beagle !== 1) return null;
    if (m.type === 'here' || m.type === 'letGo') return typeof m.n === 'number' ? { type: m.type, n: m.n } : null;
    if (m.type === 'gone' || m.type === 'loaded' || m.type === 'focused') return { type: m.type };
    if (m.type === 'dropped') {
      const { key, shiftKey, ctrlKey, altKey, metaKey } = raw as Record<string, unknown>;
      return typeof key === 'string' && typeof m.age === 'number' && m.age >= 0 ? { type: 'dropped', key, age: m.age, shiftKey: shiftKey === true, ctrlKey: ctrlKey === true, altKey: altKey === true, metaKey: metaKey === true } : null;
    }
    if (m.type === 'pressed') return typeof m.age === 'number' && m.age >= 0 ? { type: 'pressed', age: m.age } : null;
    if (m.type === 'link') {
      const { href, middle, shiftKey, ctrlKey, metaKey } = raw as Record<string, unknown>;
      if (typeof href !== 'string') return null;
      // One too long keeps a character over the limit, so it is refused in words.
      return { type: 'link', href: href.slice(0, MAX_HREF + 1), middle: middle === true, shiftKey: shiftKey === true, ctrlKey: ctrlKey === true, metaKey: metaKey === true };
    }
    if (m.type === 'height') return typeof m.height === 'number' && Number.isFinite(m.height) ? { type: 'height', height: m.height } : null;
    if (m.type === 'width') return typeof m.width === 'number' && Number.isFinite(m.width) && m.width > 0 ? { type: 'width', width: Math.min(MAX_PAGE_WIDTH, m.width) } : null;
    if (m.type === 'show') {
      const { top, height } = m;
      if (typeof top !== 'number' || !Number.isFinite(top) || typeof height !== 'number' || !Number.isFinite(height) || height < 0) return null;
      return { type: 'show', top: Math.max(0, top), height, start: m.start === true };
    }
    if (m.type === 'found') return typeof m.found === 'boolean' ? { type: 'found', found: m.found } : null;
    if (m.type === 'key') return m.key === 'escape' || m.key === 'find' ? { type: 'key', key: m.key } : null;
    if (m.type !== 'action' || typeof m.actionId !== 'string' || !ACTION_ID.test(m.actionId)) return null;
    let values: Record<string, unknown> | undefined;
    if (m.values !== null && m.values !== undefined) {
      if (typeof m.values !== 'object' || Array.isArray(m.values)) return null;
      let text: string;
      try { text = JSON.stringify(m.values); } catch { return null; }
      if (text.length > MAX_VALUES_BYTES) return null;
      values = JSON.parse(text) as Record<string, unknown>;
    }
    return { type: 'action', actionId: m.actionId, values };
  }
</script>

<script lang="ts">
  /**
   * A program's HTML page (a `frame` surface, a notice's page, a self-contained file), in an iframe with an opaque origin
   * (`sandbox="allow-scripts"` and nothing else — no same-origin, forms, popups or navigation of this window). The only way out is the port of the document the window put there (frame-life.ts), in the
   * shapes `readFrameMessage` accepts (an action, a link the user followed, its height, a part to bring into view). An action goes to `onaction`, which sends it to the
   * emitter like a button press; without one the page answers nothing. A page that leaves its frame is put back once, then taken down.
   */
  import { getContext, onMount, untrack } from 'svelte';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { FrameLife, LAST_WORD_MS, OPENS_WITHIN_MS, STILL_THERE_MS } from './frame-life';
  import { frameFocus } from './frame-focus';
  import { pagePlaces } from './page-places';
  import { offsetIn, PAGE_WANTS, scrollerOf, scrollToShow } from './page-room';
  import { originOf } from '$lib/stores/link-open.svelte';
  import { followPageLink, notNow, type LinkOutcome, type OpenPageLink } from './page-links';

  interface Props {
    html: string;
    title: string;
    /** Pushed into the page (`beagle.data`). */
    data?: Record<string, unknown>;
    /** Sends an action the page raised; resolves to a refusal in words, or null. */
    onaction?: (actionId: string, values: Record<string, unknown> | undefined) => Promise<string | null>;
    /** Names where the reader is in this page, kept over closing it and a reload. */
    place?: string;
    /** 1 is the page's own size. */
    textSize?: number;
    onfound?: (found: boolean) => void;
    onkey?: (key: 'escape' | 'find') => void;
    /** Opens a link the user followed, where that is not done the window's way (the phone). */
    openLink?: OpenPageLink;
  }

  let { html, title, data, onaction, place, textSize = 1, onfound, onkey, openLink }: Props = $props();

  const wants = getContext<((width: number) => void) | undefined>(PAGE_WANTS);
  let iframe = $state<HTMLIFrameElement | null>(null);
  /** Null until the page has reported its height once; drawn at 160px until then. */
  let height = $state<number | null>(null);
  let error = $state<string | null>(null);
  /** A key the user typed reached nobody a moment ago (frame-focus.ts). */
  let dropped = $state(false);
  let droppedEnds: ReturnType<typeof setTimeout> | undefined;
  /** The last link the user followed. */
  let link = $state<LinkOutcome | null>(null);
  const actions = allowance();
  const links = allowance();

  const scheme = $derived<Scheme>(themeStore.current.appearance);
  const life = new FrameLife();
  /** `left`: the page left twice and its frame is taken down. `silent`: it has not come yet; the frame stays, for it may still. */
  let left = $state<'left' | 'silent' | null>(null);
  // Only a new `html` changes the page; other data is pushed. A new `html` is swapped into the running page
  // when it can be (swapsInPlace), and otherwise opens it anew, back at the scroll position the user left it at.
  /** Each load has an iframe element of its own, whose window has never held another document (frame-life.ts). */
  let load = $state(life.load);
  /** Plain: the html the frame shows (or is loading), whether its document has loaded, where it was scrolled. */
  let shownHtml: string = untrack(() => html);
  let loaded = false;
  /** How far the reader is down the page. */
  let scrollTop = untrack(() => (place ? pagePlaces.get(place) : 0));
  /** Not yet put back there: the page has to be that high first. */
  let returning = scrollTop > 0;
  /** The frame's window when its document spoke: another one means the frame was moved in this window's own document. */
  let frameWindow: Window | null = null;
  let asked: ReturnType<typeof setTimeout> | undefined;
  /** Numbers the questions, so a late answer to an earlier one does not stand for the last. */
  let question = 0;

  /** The load the frame in the document was made for. */
  let drawnLoad = 0;
  /** The user was in the page when the window put another in its place: they still are. */
  let wasWithin = false;

  function open(next: number, keepFocus = true) {
    clearTimeout(asked);
    wasWithin = keepFocus && frameFocus.holds(iframe);
    loaded = false;
    left = null;
    load = next;
    watchOpening();
  }

  /** Its server may be gone, or the way to it. */
  function watchOpening() {
    asked = setTimeout(() => { left = 'silent'; }, OPENS_WITHIN_MS);
  }

  function sayLost() {
    dropped = true;
    clearTimeout(droppedEnds);
    droppedEnds = setTimeout(() => { dropped = false; }, DROPPED_SHOWN_MS);
  }

  function drawn(node: HTMLIFrameElement, forLoad: number) {
    iframe = node;
    drawnLoad = forLoad;
    const tell = (message: Record<string, unknown>) => { if (iframe === node) life.tell(message); };
    const unguard = frameFocus.guard(node, {
      tell: (allowed) => tell({ type: 'keys', allowed }),
      hand: (press) => tell({ type: 'press', ...press }),
      ask: (n) => tell({ type: 'letGo', n }),
      lost: sayLost
    });
    if (wasWithin) frameFocus.enter(node);
    wasWithin = false;
    return { destroy: () => { unguard(); if (iframe === node) iframe = null; } };
  }

  $effect(() => {
    const next = html;
    untrack(() => {
      if (next === shownHtml) return;
      const prior = shownHtml;
      shownHtml = next;
      if (loaded && life.state === 'live' && swapsInPlace(prior) && swapsInPlace(next)) life.tell({ type: 'html', html: ownViewportUnits(next) });
      else {
        link = null;
        open(life.openFresh());
      }
    });
  });
  const pageData = $derived.by(() => {
    const { html: _html, page: _page, ...rest } = data ?? {};
    return rest;
  });

  function push() {
    if (data) life.tell({ type: 'data', data: $state.snapshot(pageData) });
  }

  // A document says itself whether it is light or dark; a piece is drawn in the app's.
  const pushScheme = () => { if (!isDocument(html)) life.tell({ type: 'scheme', scheme }); };

  $effect(() => {
    void pageData;
    push();
  });
  $effect(() => {
    void scheme;
    untrack(pushScheme);
  });
  $effect(() => life.tell({ type: 'size', factor: textSize }));

  /** When the reader last had something found. */
  let finding = 0;
  /** Goes to the next (or previous) place `text` stands; `onfound` hears whether there is one. `fresh`: from the top. */
  export function find(text: string, back = false, fresh = false) {
    finding = Date.now();
    life.tell({ type: 'find', text, back, fresh });
  }
  /** For the user, who asked to be in the page. */
  export function focus() {
    if (iframe) frameFocus.enter(iframe);
  }

  // --- The box around the frame, which scrolls the page -------------------------------------
  let grown: number[] = [];
  let grownAt = 0;
  let refused: ReturnType<typeof setTimeout> | undefined;
  function setHeight(content: number) {
    const next = nextFrameHeight(content);
    clearTimeout(refused);
    if (next === height) return;
    // Another width wraps its lines anew: that is no growth of its own.
    const width = iframe?.clientWidth ?? 0;
    if (width !== grownAt) grown = [];
    grownAt = width;
    if (height !== null && next > height) {
      const now = Date.now();
      grown = grown.filter((t) => now - t < GROWTH_MS);
      if (grown.length >= MAX_GROWTHS) {
        // Late, but never cut off.
        refused = setTimeout(() => setHeight(content), GROWTH_MS);
        return;
      }
      grown.push(now);
    }
    height = next;
    // Laid out before the next frame is painted, so the page is never seen at its top first.
    if (returning) requestAnimationFrame(goBack);
  }

  /** Puts the reader back where they were, once the page is that high. */
  function goBack() {
    const box = iframe && scrollerOf(iframe);
    if (!box || !returning) return;
    const to = offsetIn(box, iframe!) + scrollTop;
    if (box.scrollHeight - box.clientHeight < to - 1) return;
    box.scrollTop = to;
    returning = false;
  }

  /** After the frame was given another box to be scrolled by (the whole window, and back). */
  export function reseat() {
    returning = scrollTop > 0;
    goBack();
    tellRoom();
  }

  function tellRoom() {
    const box = iframe && scrollerOf(iframe);
    if (!box || !iframe) return;
    const seen = Math.max(0, box.scrollTop - offsetIn(box, iframe));
    life.tell({ type: 'room', top: seen, height: box.clientHeight });
  }

  let telling = 0;
  // Capture: a scroll does not bubble, and which box scrolls the page can change.
  function onScroll(e: Event) {
    if (!iframe || !loaded || e.target !== scrollerOf(iframe)) return;
    const box = e.target as HTMLElement;
    if (!returning) {
      scrollTop = Math.max(0, Math.round(box.scrollTop - offsetIn(box, iframe)));
      if (place) pagePlaces.set(place, scrollTop);
    }
    telling ||= requestAnimationFrame(() => { telling = 0; tellRoom(); });
  }

  /** The reader moved it themselves: they are not put back any more. */
  const stay = () => { returning = false; };

  function show(m: { top: number; height: number; start: boolean }) {
    const box = iframe && scrollerOf(iframe);
    if (!box) return;
    const at = offsetIn(box, iframe!);
    // A part of the page is inside its frame, whatever the page says.
    const top = Math.min(m.top, iframe!.clientHeight);
    box.scrollTop = scrollToShow(box.scrollTop, box.clientHeight, at + top, Math.min(m.height, iframe!.clientHeight - top), m.start);
  }

  function gone() {
    clearTimeout(asked);
    const moved = !!iframe && iframe.contentWindow !== frameWindow;
    // A page that left does not get the keyboard back by itself: the user may be typing elsewhere by the time it is there.
    if (life.gone(moved) === 'again') open(life.open(), moved);
    else left = 'left';
  }

  /** What loaded in the frame may not be the page (frame-life.ts): only the page can answer. */
  function check() {
    clearTimeout(asked);
    if (!life.doubtful) return;
    asked = setTimeout(() => (asked = setTimeout(gone, LAST_WORD_MS)), STILL_THERE_MS);
    life.tell({ type: 'there', n: ++question });
  }

  function onLoad() {
    life.loaded();
    if (life.state === 'live') check();
  }

  /** What a page may send of one kind; the user's links do not wait for its actions. */
  function allowance(): () => boolean {
    let tokens = ACTION_BURST;
    let refilled = Date.now();
    return () => {
      const now = Date.now();
      tokens = Math.min(ACTION_BURST, tokens + ((now - refilled) / 1000) * ACTION_PER_SECOND);
      refilled = now;
      if (tokens < 1) return false;
      tokens -= 1;
      return true;
    };
  }

  async function onPage(port: MessagePort, raw: unknown) {
    if (!life.speaks(port)) return;
    const m = readFrameMessage(raw);
    if (!m) return;
    if (m.type === 'gone') return gone();
    if (m.type === 'pressed') return iframe ? frameFocus.pressed(iframe, m.age) : undefined;
    if (m.type === 'focused') return iframe ? frameFocus.arrived(iframe) : undefined;
    if (m.type === 'dropped') return iframe ? frameFocus.dropped(iframe, m, m.age) : undefined;
    if (m.type === 'letGo') return iframe ? frameFocus.letGo(iframe, m.n) : undefined;
    if (m.type === 'here') {
      if (m.n === question) clearTimeout(asked);
      return;
    }
    if (m.type === 'loaded') {
      loaded = true;
      life.saidLoaded();
      returning = scrollTop > 0;
      goBack();
      return check();
    }
    if (m.type === 'height') {
      return setHeight(m.height);
    }
    if (m.type === 'width') return wants?.(m.width);
    if (m.type === 'found') {
      finding = m.found ? Date.now() : 0;
      return onfound?.(m.found);
    }
    // A key or a press of the user's is in the page only while the page has the focus. Said at any other time, it is the page's own idea.
    const within = document.activeElement === iframe;
    // What the reader looks at moves for the reader only: they are in the page, or asked the window to find something in it.
    if (m.type === 'show') return within || Date.now() - finding < 500 ? show(m) : undefined;
    if (m.type === 'key') return within ? onkey?.(m.key) : undefined;
    if (m.type === 'link') {
      if (!iframe) return;
      // A middle press gives a frame no focus, but the pointer is on it.
      const followed = within || (m.middle && iframe.matches(':hover'));
      link = followed && links() ? await followPageLink(m, openLink ?? originOf(iframe)) : notNow(m);
      return;
    }
    if (m.type !== 'action' || !onaction || !actions()) return;
    error = await onaction(m.actionId, m.values);
  }

  onMount(() => {
    const onHello = (event: MessageEvent) => {
      if (!iframe || event.source !== iframe.contentWindow) return;
      const m = event.data as { beagle?: unknown; type?: unknown } | null;
      const port = event.ports[0];
      if (!port || m?.beagle !== 1 || m.type !== 'hello') return;
      // The frame was moved in this window's own document, which loads the empty page in it once more.
      if (life.state === 'live' && iframe.contentWindow !== frameWindow) return gone();
      if (!life.hello(drawnLoad, port)) return;
      clearTimeout(asked);
      left = null;
      frameWindow = iframe.contentWindow;
      port.onmessage = (e) => void onPage(port, e.data);
      // Where the browser tells (Chromium): the document is gone, even one that did not say so.
      port.addEventListener('close', () => { if (life.speaks(port)) gone(); });
      life.tell({ type: 'page', html: frameDocument(shownHtml, scheme), reader: isDocument(shownHtml) });
      push();
      if (textSize !== 1) life.tell({ type: 'size', factor: textSize });
      tellRoom();
      frameFocus.fresh(iframe);
    };
    watchOpening();
    window.addEventListener('message', onHello);
    document.addEventListener('scroll', onScroll, { capture: true, passive: true });
    for (const type of ['wheel', 'touchmove', 'keydown']) document.addEventListener(type, stay, { capture: true, passive: true });
    const box = iframe && scrollerOf(iframe);
    const sizes = box && typeof ResizeObserver !== 'undefined' ? new ResizeObserver(tellRoom) : null;
    if (box) sizes?.observe(box);
    return () => {
      window.removeEventListener('message', onHello);
      document.removeEventListener('scroll', onScroll, { capture: true });
      for (const type of ['wheel', 'touchmove', 'keydown']) document.removeEventListener(type, stay, { capture: true });
      sizes?.disconnect();
      cancelAnimationFrame(telling);
      clearTimeout(asked);
      clearTimeout(refused);
      clearTimeout(droppedEnds);
      life.end();
    };
  });
</script>

{#if left}
  <div class="left" role="status" data-testid="frame-left">
    <p>{left === 'left' ? 'This page left or reloaded itself twice within a few seconds, so it was closed.' : 'This page is taking long to open. It is shown here as soon as it comes.'}</p>
    <button type="button" onclick={() => open(life.openFresh())}>{left === 'left' ? 'Show the page again' : 'Try again'}</button>
  </div>
{/if}
{#if left !== 'left'}
  <!-- A screen reader can move the focus into a frame by ways nobody can tell from the page's own; this one is always the user's. -->
  <div class="way-in">
    <button type="button" class="go-in" data-answers-nothing data-testid="frame-go-in" aria-label={`Go into the page: ${title}`}
      onclick={() => iframe && frameFocus.enter(iframe)}>Go into the page</button>
  </div>
  {#key load}
    <iframe use:drawn={load} {title} sandbox="allow-scripts" src={FRAME_PAGE} scrolling="no"
      referrerpolicy="no-referrer" style:height={`${height ?? 160}px`} onload={onLoad}></iframe>
  {/key}
{/if}
{#if link}
  <div class="link" class:error={!link.opened} role={link.opened ? 'status' : 'alert'} data-testid="frame-link">
    {link.opened ? 'Opened' : 'Not opened:'}{' '}<span class="address">{link.address}</span>{#if link.why}{'. '}{link.why}{/if}
  </div>
{/if}
{#if error}<div class="error" role="alert">{error}</div>{/if}
{#if dropped}<div class="dropped" role="status" data-testid="frame-dropped">A key you typed was lost while the keyboard moved to or from this page.</div>{/if}

<style>
  /* As high as its page: the box around it is the one that scrolls (page-room.ts). */
  iframe {
    width: 100%;
    border: none;
    display: block;
    background: transparent;
    flex: none;
  }
  /* Seen while it has the focus; out of the layout, so the frame does not move. At the end of the line: a page's heading is at its start. */
  .way-in {
    position: relative;
    z-index: 1;
    flex: none;
    height: 0;
  }
  .go-in {
    position: absolute;
    top: 4px;
    right: 14px;
    padding: 1px 8px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    font-family: inherit;
    font-size: calc(11 * var(--px));
    cursor: pointer;
  }
  .go-in:hover {
    background: var(--bg-hover);
  }
  .go-in:focus {
    outline: 1px solid var(--accent);
    outline-offset: 1px;
  }
  .go-in:not(:focus) {
    width: 1px;
    height: 1px;
    padding: 0;
    border: 0;
    overflow: hidden;
    clip-path: inset(50%);
    white-space: nowrap;
  }
  .left {
    padding: 12px;
    color: var(--text-muted);
  }
  .link {
    flex: none;
    max-height: 5em;
    overflow: auto;
    padding: 4px 14px;
    color: var(--text-muted);
    font-size: calc(11 * var(--px));
  }
  .address {
    overflow-wrap: anywhere;
    user-select: text;
  }
  /* In view wherever the reader is in a long page. */
  .dropped {
    position: sticky;
    bottom: 0;
    flex: none;
    padding: 4px 14px;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    font-size: calc(11 * var(--px));
  }
  .error {
    padding: 4px 14px;
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
</style>
