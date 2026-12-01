<script lang="ts" module>
  /**
   * The policy an option's preview is drawn under: it may style itself and show inline images, and
   * nothing else — no script (the frame has no `allow-scripts` either), no fetch, no fonts or
   * frames from anywhere.
   */
  export const PREVIEW_CSP =
    "default-src 'none'; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; media-src data: blob:; " +
    "connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'";

  export function previewDocument(html: string): string {
    return `<!doctype html><html><head><meta http-equiv="Content-Security-Policy" content="${PREVIEW_CSP}">` +
      '<meta charset="utf-8"><style>html{color-scheme:light dark;font:12px system-ui,sans-serif}body{margin:0}</style>' +
      `</head><body>${html}</body></html>`;
  }

  export const MAX_PREVIEW_HEIGHT = 260;
</script>

<script lang="ts">
  /**
   * An option's mockup. The agent's HTML is drawn in the window's own document only through a
   * frame: in a shadow root (what interview.html does, safe there because the page is itself a
   * sandboxed frame) an `onerror` attribute would run in the app. The frame is sandboxed WITHOUT
   * `allow-scripts`, so nothing in it runs; `allow-same-origin` is only so its height can be read.
   */
  import InterviewMarkdown from './InterviewMarkdown.svelte';

  interface Props {
    html?: string;
    markdown?: string;
    label: string;
  }

  let { html, markdown, label }: Props = $props();

  let height = $state(120);

  function measure(e: Event) {
    const frame = e.currentTarget as HTMLIFrameElement;
    const h = frame.contentDocument?.documentElement.scrollHeight;
    if (typeof h === 'number' && h > 0) height = Math.min(MAX_PREVIEW_HEIGHT, h + 2);
  }
</script>

<div class="preview" data-testid="option-preview">
  {#if html}
    <iframe title="Preview: {label}" sandbox="allow-same-origin" srcdoc={previewDocument(html)} referrerpolicy="no-referrer"
      style:height="{height}px" onload={measure}></iframe>
  {:else if markdown}
    <InterviewMarkdown text={markdown} />
  {/if}
</div>

<style>
  .preview {
    margin-top: 4px;
    border: 1px dashed var(--border-color);
    border-radius: 4px;
    padding: 6px;
    background: var(--bg-primary);
    overflow: auto;
    max-height: 272px;
  }
  iframe {
    display: block;
    width: 100%;
    border: none;
    background: transparent;
    pointer-events: none;
  }
</style>
