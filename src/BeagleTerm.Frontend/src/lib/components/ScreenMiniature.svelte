<script lang="ts">
  /**
   * A terminal's whole screen at its own geometry, scaled as one to the width it is given: what a preview column shows
   * of a docked terminal and of one that runs in the background. Measured, never guessed from a font metric.
   */
  import { previewScale } from '$lib/utils/dock-tile';
  import { runStyle } from '$lib/utils/preview-style';
  import type { Miniature } from '$lib/utils/preview-style';

  let { screen }: { screen: Miniature } = $props();

  let viewWidth = $state(0);
  let screenWidth = $state(0);
  let screenHeight = $state(0);
  const scale = $derived(previewScale(viewWidth, screenWidth));
</script>

<div class="dock-view" aria-hidden="true" data-testid="dock-view" bind:clientWidth={viewWidth}
  style:height={screenHeight ? `${Math.ceil(screenHeight * scale)}px` : null}
  style:background-color={screen.bg}>
  <div
    class="dock-screen"
    data-testid="dock-mini"
    data-cols={screen.cols}
    data-rows={screen.rows}
    bind:offsetWidth={screenWidth}
    bind:offsetHeight={screenHeight}
    style:color={screen.fg}
    style:width="{screen.cols}ch"
    style:transform="scale({scale})"
  ><pre class="dock-screen-rows" data-testid="dock-preview">{#if screen.runs}{#each screen.runs as row, i}{#each row as run}<span style={runStyle(run, screen.defaults)}>{run.t}</span>{/each}{#if i < screen.runs.length - 1}{'\n'}{/if}{/each}{:else}{screen.lines.join('\n')}{/if}</pre></div>
</div>

<style>
  .dock-view {
    flex: 1 1 100%;
    position: relative;
    min-width: 0;
    min-height: 24px;
    overflow: hidden;
    border-radius: 3px;
    background-color: var(--term-bg, rgba(0, 0, 0, 0.35));
    pointer-events: none;
  }

  .dock-screen {
    position: absolute;
    top: 0;
    left: 0;
    transform-origin: top left;
    font-family: var(--font-mono, monospace);
    font-size: calc(12 * var(--px));
    line-height: 1.2;
  }

  .dock-screen-rows {
    margin: 0;
    font: inherit;
    white-space: pre;
  }
</style>
