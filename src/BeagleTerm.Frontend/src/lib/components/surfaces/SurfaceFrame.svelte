<script lang="ts" module>
  /**
   * The document a `frame` surface runs in. The policy is the FIRST thing in the head, before any of
   * the program's markup: a page's own `<head>` cannot come earlier, and a policy met later (in the
   * body, where a second head's tags land) can only narrow this one. `connect-src`, `frame-src` and
   * `form-action` are 'none': the page can draw and script itself, never reach out.
   */
  export const FRAME_CSP =
    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; " +
    "font-src data:; media-src data: blob:; connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'";

  /**
   * What a page reaches the app through: window.beagle.action(id, values), onData(fn), data. It also tells the
   * window the page's height and scroll position, and takes a new body in place (`html`, see `swapsInPlace`) or a
   * scroll position to return to (`scroll`) — only from the window that holds it.
   *
   * The height is the root's box, never `scrollHeight`: that is at least the frame's own viewport, so a page
   * could only ever report itself taller and its panel never shrank back after its content did.
   */
  const BRIDGE = `(() => {
    let data = null; const fns = [];
    window.beagle = Object.freeze({
      get data() { return data; },
      onData(fn) { if (typeof fn === 'function') { fns.push(fn); if (data !== null) fn(data); } },
      action(id, values) { parent.postMessage({ beagle: 1, type: 'action', actionId: String(id), values: values ?? null }, '*'); },
    });
    const root = document.documentElement;
    addEventListener('message', (e) => {
      if (e.source !== parent || !e.data || e.data.beagle !== 1) return;
      const m = e.data;
      if (m.type === 'data') { data = m.data; for (const fn of fns) { try { fn(data); } catch (err) { console.error(err); } } }
      else if (m.type === 'html' && typeof m.html === 'string') { const top = scrollY; document.body.innerHTML = m.html; scrollTo(0, top); }
      else if (m.type === 'scroll' && typeof m.top === 'number') scrollTo(0, m.top);
    });
    const report = () => parent.postMessage({ beagle: 1, type: 'height', height: Math.ceil(root.getBoundingClientRect().height) }, '*');
    let top = -1;
    addEventListener('scroll', () => {
      const t = Math.round(scrollY);
      if (t !== top) { top = t; parent.postMessage({ beagle: 1, type: 'scroll', top: t }, '*'); }
    }, { passive: true });
    addEventListener('load', () => { report(); const ro = new ResizeObserver(report); ro.observe(root); ro.observe(document.body); });
  })();`;

  /**
   * The frame's document scrolls itself and never hands a wheel or a swipe on to the panel, the terminal or the
   * column around it (overscroll-behavior on the root scroller is what stops chaining out of an iframe).
   */
  const FRAME_STYLE = 'html{color-scheme:light dark;font:12px system-ui,sans-serif;overscroll-behavior:contain}';

  export function frameDocument(html: string): string {
    return `<!doctype html><html><head><meta http-equiv="Content-Security-Policy" content="${FRAME_CSP}">` +
      `<meta charset="utf-8"><script>${BRIDGE}<\/script>` +
      `<style>${FRAME_STYLE}</style></head><body>${html}</body></html>`;
  }

  /**
   * Whether a page's next `html` can replace its body in place instead of reloading the frame. A reload restarts
   * the page — its scroll goes back to the top, it flashes, its height is measured again — and a program that
   * re-posts a status page every few seconds did that on every refresh. A page with no script has no state a
   * reload would reset, so its body is swapped. A script (or a document-level tag the body cannot take) reloads,
   * and the frame's scroll position is restored after.
   */
  export function swapsInPlace(html: string): boolean {
    return !/<\s*(script|html|head|body|base)\b/i.test(html);
  }

  /** The tallest a frame is drawn, whatever it reports; the panel's CSS caps it lower (`--surface-frame-max`). */
  export const MAX_FRAME_HEIGHT = 10_000;
  export const MIN_FRAME_HEIGHT = 40;

  /**
   * The frame's height for the content height the page reported, given the height it has. It grows with its
   * content at once, and keeps its height while its content shrinks a little: every change of a panel's height
   * resizes the terminal under it (a redraw of its whole screen) and moves what is below it, and a refreshing
   * page whose rows come and go would otherwise do that on every refresh. Content that halves gives the room
   * back. `current` null: the first measurement, taken as it is.
   */
  export function nextFrameHeight(current: number | null, content: number): number {
    const want = Math.max(MIN_FRAME_HEIGHT, Math.min(MAX_FRAME_HEIGHT, Math.ceil(content)));
    if (current === null || want >= current || want < current / 2) return want;
    return current;
  }

  export const ACTION_ID = /^[A-Za-z0-9_.:-]{1,64}$/;
  export const MAX_VALUES_BYTES = 16 * 1024;
  /** Actions a page may raise: a burst of 5, then 2 a second. */
  export const ACTION_BURST = 5;
  export const ACTION_PER_SECOND = 2;

  /** A message from the frame, if it is one we take. */
  export function readFrameMessage(raw: unknown):
    | { type: 'action'; actionId: string; values: Record<string, unknown> | undefined }
    | { type: 'height'; height: number }
    | { type: 'scroll'; top: number }
    | null {
    if (!raw || typeof raw !== 'object') return null;
    const m = raw as { beagle?: unknown; type?: unknown; actionId?: unknown; values?: unknown; height?: unknown; top?: unknown };
    if (m.beagle !== 1) return null;
    if (m.type === 'height') return typeof m.height === 'number' && Number.isFinite(m.height) ? { type: 'height', height: m.height } : null;
    if (m.type === 'scroll') return typeof m.top === 'number' && Number.isFinite(m.top) && m.top >= 0 ? { type: 'scroll', top: m.top } : null;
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
   * A `frame` surface: a program's full HTML page, in an iframe with an opaque origin
   * (`sandbox="allow-scripts"` and nothing else — no same-origin, forms, popups or navigation of
   * this window). The only way out is postMessage, and only from THIS frame's window, in the
   * shapes `readFrameMessage` accepts (an action, its height, its scroll position). An action goes back to the emitter like a button press.
   */
  import { onMount, untrack } from 'svelte';
  import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';

  interface Props {
    surface: Surface;
  }

  let { surface }: Props = $props();

  let iframe = $state<HTMLIFrameElement | null>(null);
  /** Null until the page has reported its height once; drawn at 160px until then. */
  let height = $state<number | null>(null);
  let error = $state<string | null>(null);
  let tokens = ACTION_BURST;
  let refilled = Date.now();

  const html = $derived(typeof surface.data.html === 'string' ? surface.data.html : '');
  // Only a new `html` changes the page; other data is pushed. A new `html` is swapped into the running page
  // when it can be (swapsInPlace), and otherwise reloads it, back at the scroll position the user left it at.
  // The first document is set before the frame is first drawn, so it loads once and never as an empty page.
  let srcdoc = $state(untrack(() => frameDocument(html)));
  /** Plain: the html the frame shows (or is loading), whether its document has loaded, where it was scrolled. */
  let shownHtml: string | null = untrack(() => html);
  let loaded = false;
  let scrollTop = 0;
  $effect(() => {
    const next = html;
    untrack(() => {
      if (next === shownHtml) return;
      const prior = shownHtml;
      shownHtml = next;
      const win = iframe?.contentWindow;
      if (loaded && win && prior !== null && swapsInPlace(prior) && swapsInPlace(next)) {
        win.postMessage({ beagle: 1, type: 'html', html: next }, '*');
        return;
      }
      loaded = false;
      srcdoc = frameDocument(next);
    });
  });
  const pageData = $derived.by(() => {
    const { html: _html, ...rest } = surface.data;
    return rest;
  });

  function push() {
    iframe?.contentWindow?.postMessage({ beagle: 1, type: 'data', data: $state.snapshot(pageData) }, '*');
  }

  $effect(() => {
    void pageData;
    push();
  });

  function onLoad() {
    loaded = true;
    push();
    if (scrollTop > 0) iframe?.contentWindow?.postMessage({ beagle: 1, type: 'scroll', top: scrollTop }, '*');
  }

  function take(): boolean {
    const now = Date.now();
    tokens = Math.min(ACTION_BURST, tokens + ((now - refilled) / 1000) * ACTION_PER_SECOND);
    refilled = now;
    if (tokens < 1) return false;
    tokens -= 1;
    return true;
  }

  onMount(() => {
    const onMessage = async (event: MessageEvent) => {
      if (!iframe || event.source !== iframe.contentWindow) return;
      const m = readFrameMessage(event.data);
      if (!m) return;
      if (m.type === 'height') {
        const next = nextFrameHeight(height, m.height);
        if (next !== height) height = next;
        return;
      }
      if (m.type === 'scroll') {
        scrollTop = m.top;
        return;
      }
      if (surface.state === 'closed' || !take()) return;
      error = await surfaces.act(surface, m.actionId, m.values);
    };
    window.addEventListener('message', onMessage);
    return () => window.removeEventListener('message', onMessage);
  });
</script>

<iframe bind:this={iframe} title={surface.title ?? surface.id} sandbox="allow-scripts" {srcdoc}
  referrerpolicy="no-referrer" style:height="{height ?? 160}px" onload={onLoad}></iframe>
{#if error}<div class="error" role="alert">{error}</div>{/if}

<style>
  /* The page's own document is the panel's one scroller: the frame is as tall as its content up to the cap its
     container sets (`--surface-frame-max`; SurfaceCard), or shrinks to the room a fixed box leaves it (a flex
     item there: the agent carousel), and the page scrolls past that. */
  iframe {
    width: 100%;
    border: none;
    display: block;
    background: transparent;
    max-height: var(--surface-frame-max, 60vh);
    flex: 0 1 auto;
    min-height: 40px;
  }
  .error {
    color: var(--accent-red, #d66);
    font-size: calc(11 * var(--px));
  }
</style>
