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

  /** What a page reaches the app through: window.beagle.action(id, values), onData(fn), data. */
  const BRIDGE = `(() => {
    let data = null; const fns = [];
    window.beagle = Object.freeze({
      get data() { return data; },
      onData(fn) { if (typeof fn === 'function') { fns.push(fn); if (data !== null) fn(data); } },
      action(id, values) { parent.postMessage({ beagle: 1, type: 'action', actionId: String(id), values: values ?? null }, '*'); },
    });
    addEventListener('message', (e) => {
      if (e.source !== parent || !e.data || e.data.beagle !== 1 || e.data.type !== 'data') return;
      data = e.data.data; for (const fn of fns) { try { fn(data); } catch (err) { console.error(err); } }
    });
    const report = () => parent.postMessage({ beagle: 1, type: 'height', height: document.documentElement.scrollHeight }, '*');
    addEventListener('load', () => { report(); new ResizeObserver(report).observe(document.documentElement); });
  })();`;

  export function frameDocument(html: string): string {
    return `<!doctype html><html><head><meta http-equiv="Content-Security-Policy" content="${FRAME_CSP}">` +
      `<meta charset="utf-8"><script>${BRIDGE}<\/script>` +
      `<style>html{color-scheme:light dark;font:12px system-ui,sans-serif}</style></head><body>${html}</body></html>`;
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
    | null {
    if (!raw || typeof raw !== 'object') return null;
    const m = raw as { beagle?: unknown; type?: unknown; actionId?: unknown; values?: unknown; height?: unknown };
    if (m.beagle !== 1) return null;
    if (m.type === 'height') return typeof m.height === 'number' && Number.isFinite(m.height) ? { type: 'height', height: m.height } : null;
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
   * this window). The only way out is postMessage, and only from THIS frame's window, in the two
   * shapes `readFrameMessage` accepts. An action goes back to the emitter like a button press.
   */
  import { onMount } from 'svelte';
  import { surfaces, type Surface } from '$lib/stores/surfaces.svelte';

  interface Props {
    surface: Surface;
  }

  let { surface }: Props = $props();

  let iframe = $state<HTMLIFrameElement | null>(null);
  let height = $state(160);
  let error = $state<string | null>(null);
  let tokens = ACTION_BURST;
  let refilled = Date.now();

  const html = $derived(typeof surface.data.html === 'string' ? surface.data.html : '');
  // Re-rendering the document restarts the page; only a new `html` does that. Other data is pushed.
  const srcdoc = $derived(frameDocument(html));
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
        height = Math.max(40, Math.min(m.height, Math.round(window.innerHeight * 0.6)));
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
  referrerpolicy="no-referrer" style:height="{height}px" onload={push}></iframe>
{#if error}<div class="error" role="alert">{error}</div>{/if}

<style>
  iframe {
    width: 100%;
    border: none;
    display: block;
    background: transparent;
  }
  .error {
    color: var(--accent-red, #d66);
    font-size: 11px;
  }
</style>
