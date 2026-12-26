<script lang="ts">
  /**
   * An agent's markdown in the interview: the surfaces' sanitizing renderer (raw HTML escaped,
   * forms, frames and images removed), plain text until it has loaded. InterviewSurface starts the load.
   */
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';

  interface Props {
    text: string;
    class?: string;
  }

  let { text, class: className = '' }: Props = $props();

  const html = $derived(markdownRenderer.renderSurface && text ? markdownRenderer.renderSurface(text) : null);
</script>

{#if html}
  <!-- Sanitized by renderSurfaceMarkdown. -->
  <div class="md {className}">{@html html}</div>
{:else if text}
  <div class="md plain {className}">{text}</div>
{/if}

<style>
  .md :global(p) {
    margin: 0 0 6px;
  }
  .md :global(p:last-child) {
    margin-bottom: 0;
  }
  .md :global(ul),
  .md :global(ol) {
    margin: 0 0 6px;
    padding-left: 20px;
  }
  .md :global(h1),
  .md :global(h2),
  .md :global(h3),
  .md :global(h4) {
    margin: 8px 0 4px;
    font-size: 1em;
  }
  .md :global(code) {
    font-family: var(--font-mono);
    background: var(--bg-secondary);
    padding: 0 3px;
    border-radius: 3px;
  }
  .md :global(pre) {
    background: var(--bg-secondary);
    padding: 6px 8px;
    border-radius: 4px;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    margin: 0 0 6px;
  }
  .md :global(pre code) {
    background: none;
    padding: 0;
  }
  .plain {
    white-space: pre-wrap;
  }
</style>
