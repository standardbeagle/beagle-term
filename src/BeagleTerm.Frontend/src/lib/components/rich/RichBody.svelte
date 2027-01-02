<script lang="ts">
  /**
   * An agent's markdown, drawn rich: the one body renderer for notices and questions. Markdown with
   * math (KaTeX), tables, task lists and https/data images, plus drawn blocks — ```mermaid diagrams,
   * ```chart charts (the `chart` surface format), and ```tree / `tree` output as a collapsible file
   * tree. Plain text until the renderer has loaded; mermaid and the chart drawing load only for a
   * body that has one.
   *
   * Everything is untrusted: `renderNoticeMarkdown` escapes raw HTML and runs the document
   * sanitizer, and diagrams are sanitized again when drawn (utils/rich-blocks.ts). It knows nothing
   * of where it is shown; the caller sizes and frames it.
   *
   * Props:
   * - `markdown` — the body (required).
   * - `maxDiagrams` — at most this many ```mermaid / ```chart blocks are drawn, the rest stay code
   *   with a note. Can only tighten the default and ceiling, 8.
   * - `maxDiagramChars` — a block's source above this stays code. Can only tighten the defaults
   *   (mermaid 20,000 characters, chart 32 KiB).
   * - `class`, `testid` — passed to the root element.
   *
   * <RichBody markdown={notice.body} />
   */
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { copyClickedCode } from '$lib/utils/markdown-actions';

  interface Props {
    markdown: string;
    maxDiagrams?: number;
    maxDiagramChars?: number;
    /** False: never fetch an image (a Program Question body); inline data: images still show. */
    remoteImages?: boolean;
    class?: string;
    testid?: string;
  }

  let { markdown, maxDiagrams, maxDiagramChars, remoteImages = true, class: className = '', testid }: Props = $props();

  let el = $state<HTMLElement | null>(null);
  const html = $derived(markdown && markdownRenderer.renderRich ? markdownRenderer.renderRich(markdown, { maxBlocks: maxDiagrams, maxSourceChars: maxDiagramChars, remoteImages }) : null);

  $effect(() => {
    if (markdown) void markdownRenderer.ensure();
  });

  // Draw the body's diagrams and charts once its HTML is on the page, and again when it changes.
  $effect(() => {
    if (!html || !el) return;
    return markdownRenderer.hydrate(el);
  });
</script>

{#if html}
  <!-- Sanitized by renderNoticeMarkdown: raw HTML escaped, forms, frames and scripts removed. -->
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
  <div class="rich-body {className}" data-testid={testid} bind:this={el} onclick={(e) => void copyClickedCode(e)}>{@html html}</div>
{:else if markdown}
  <pre class="rich-body plain {className}" data-testid={testid}>{markdown}</pre>
{/if}

<style>
  .rich-body :global(p) {
    margin: 0 0 8px;
  }
  .rich-body :global(p:last-child) {
    margin-bottom: 0;
  }
  .rich-body :global(ul),
  .rich-body :global(ol) {
    margin: 0 0 8px;
    padding-left: 20px;
  }
  .rich-body :global(h1),
  .rich-body :global(h2),
  .rich-body :global(h3),
  .rich-body :global(h4) {
    margin: 10px 0 4px;
    font-size: 1.05em;
  }
  .rich-body :global(code) {
    font-family: var(--font-mono);
    background: var(--surface-raised);
    padding: 0 3px;
    border-radius: 3px;
    /* As it is written: no space is dropped, it wraps to the width, and its direction stays its own. */
    white-space: break-spaces;
    overflow-wrap: anywhere;
    unicode-bidi: isolate;
  }
  .rich-body :global(pre) {
    background: var(--surface-raised);
    padding: 6px 8px;
    border-radius: 4px;
    overflow-x: auto;
    margin: 0 0 8px;
  }
  .rich-body :global(pre code) {
    background: none;
    padding: 0;
    white-space: inherit;
    overflow-wrap: inherit;
  }
  .rich-body :global(table) {
    border-collapse: collapse;
    margin: 0 0 8px;
    display: block;
    overflow-x: auto;
  }
  .rich-body :global(th),
  .rich-body :global(td) {
    border: 1px solid var(--border);
    padding: 2px 8px;
    text-align: left;
  }
  .rich-body :global(th) {
    background: var(--surface-raised);
  }
  .rich-body :global(img) {
    max-width: 100%;
    height: auto;
  }
  .rich-body :global(.md-image-blocked) {
    color: var(--text-muted);
  }
  .rich-body :global(.task-list-item),
  .rich-body :global(li:has(> .task-box)) {
    list-style: none;
  }
  .rich-body :global(.math-display) {
    overflow-x: auto;
  }
  /* Drawn blocks */
  .rich-body :global(.md-rich) {
    margin: 0 0 8px;
  }
  .rich-body :global(.md-rich[data-rich-state='loading'] .md-rich-source) {
    opacity: 0.6;
  }
  .rich-body :global(.md-rich-error),
  .rich-body :global(.md-rich-note) {
    margin: 0 0 4px;
    color: var(--intent-warning);
    font-size: 0.92em;
  }
  .rich-body :global(.md-rich-diagram) {
    max-height: 640px;
  }
  /* File tree */
  .rich-body :global(.md-tree) {
    margin: 0 0 8px;
    font-family: var(--font-mono);
    font-size: 0.92em;
  }
  .rich-body :global(.md-tree ul) {
    list-style: none;
    margin: 0;
    padding-left: 16px;
  }
  .rich-body :global(.md-tree > ul) {
    padding-left: 0;
  }
  .rich-body :global(.md-tree summary) {
    cursor: pointer;
  }
  .rich-body :global(.md-tree li:not(:has(details))) {
    padding-left: 14px;
  }
  .rich-body :global(.md-tree-icon) {
    width: 13px;
    height: 13px;
    vertical-align: -2px;
    margin-right: 4px;
  }
  .rich-body :global(.md-tree-dir .md-tree-icon) {
    fill: var(--obj-dir);
  }
  .rich-body :global(.md-tree-file .md-tree-icon) {
    fill: none;
    stroke: var(--obj-file);
    stroke-width: 1.2;
  }
  .rich-body :global(.md-tree-note),
  .rich-body :global(.md-tree-caption) {
    color: var(--text-muted);
  }
  .plain {
    white-space: pre-wrap;
    margin: 0;
    font: inherit;
    background: none;
    padding: 0;
  }
</style>
