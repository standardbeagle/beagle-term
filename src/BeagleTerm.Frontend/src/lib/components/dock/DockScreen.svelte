<script lang="ts">
  /** What a docked card shows of its process: the end of its screen, or an agent's latest words. */
  import ScreenMiniature from '../ScreenMiniature.svelte';
  import { miniatureOf, runStyle } from '$lib/utils/preview-style';
  import type { processPreview } from '$lib/stores/process-preview.svelte';

  let { chatLines, preview, scaled }: {
    chatLines: string[];
    /** The screen as its daemon sends it; absent for a chat or a page, which have none. */
    preview: ReturnType<typeof processPreview.get>;
    /** The whole screen scaled to the card's width, in place of its bottom rows clipped to it. */
    scaled: boolean;
  } = $props();

  // The miniature is only drawn for a screen the daemon described; anything else keeps the plain
  // tail. It is NEVER scaled to the terminal's width: a 200-column terminal shrunk into a ~250px card
  // is ~1px text. The text stays at the card's readable size and the card clips the columns that do
  // not fit (the left-hand edge, where lines start), so nothing is wider than the card.
  const miniature = $derived(miniatureOf(preview?.screen));
</script>

{#if chatLines.length > 0}
  <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{chatLines.join('\n')}</pre>
{:else if preview && preview.lines.some((l) => l.trim() !== '')}
  {#if miniature && scaled}
    <ScreenMiniature screen={miniature} />
  {:else if miniature}
    <!--
      The panel's rows at a fixed, readable size, clipped to the card's width: the card never
      scrolls sideways and never scales a wide terminal down to illegibility. The bottom rows
      (where the prompt is) win when the card is shorter than the screen.
    -->
    <div
      class="dock-mini"
      aria-hidden="true"
      data-testid="dock-mini"
      data-cols={miniature.cols}
      style:background-color={miniature.bg}
    >
      <pre
        class="dock-preview dock-preview-mini"
        data-testid="dock-preview"
        style:color={miniature.fg}
      >{#if miniature.runs}{#each miniature.runs as row, i}{#each row as run}<span style={runStyle(run, miniature.defaults)}>{run.t}</span>{/each}{#if i < miniature.runs.length - 1}{'\n'}{/if}{/each}{:else}{miniature.lines.join('\n')}{/if}</pre>
    </div>
  {:else}
    <pre class="dock-preview" aria-hidden="true" data-testid="dock-preview">{preview.lines.join('\n')}</pre>
  {/if}
{/if}

<style>
  .dock-preview {
    flex: 1 1 100%;
    margin: 0;
    padding: 4px 6px;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
    color: var(--term-fg, inherit);
    font-family: var(--font-mono, monospace);
    font-size: 9px;
    line-height: 1.25;
    white-space: pre;
    overflow: hidden; /* a glance, not a viewport: the line is cut, never wrapped */
    text-overflow: clip;
    max-height: calc(4 * 1.25em + 8px);
    opacity: 0.9;
    pointer-events: none;
  }

  /* The miniature's frame: exactly the card's width, so a wide terminal is clipped, never scaled or scrolled. */
  .dock-mini {
    flex: 1 1 100%;
    min-width: 0;
    max-width: 100%;
    max-height: 220px;
    display: flex;
    flex-direction: column;
    justify-content: flex-end; /* a short card keeps the bottom rows */
    overflow: hidden;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
  }

  .dock-preview-mini {
    flex: none;
    padding: 0 6px;
    max-height: none;
    max-width: 100%;
    border-radius: 0;
    line-height: 1.2;
    background: transparent;
  }
</style>
