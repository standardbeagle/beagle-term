<script lang="ts">
  /**
   * Letters the user typed that the program has not shown yet, at its cursor, dimmer and underlined. Drawn over the terminal and
   * never written into it, so the program's own drawing simply takes their place. Nothing is drawn where the place is not certain
   * (terminal/typing-spot.ts); the note in the header says it all, also to a screen reader.
   *
   * With `ahead` (an echo that takes long) letters are drawn at once instead, where terminal/echo-prediction.ts expects them.
   */
  import type { Terminal } from '@xterm/xterm';
  import type { EchoLetters } from '$lib/terminal/echo-prediction';
  import { lettersToDraw, linesOf, rowOf, type SpotLine } from '$lib/terminal/typing-spot';
  import { typingQueues } from '$lib/stores/typing-queues.svelte';

  interface Props { processId: string; terminal: Terminal; wrapper: HTMLElement; ahead?: EchoLetters | null }
  let { processId, terminal, wrapper, ahead = null }: Props = $props();

  const view = $derived(typingQueues.viewOf(processId));
  const letters = $derived(view ? lettersToDraw(view) : null);
  /** Bumped when the terminal has drawn or scrolled: the place is looked up again. */
  let drawn = $state(0);
  $effect(() => {
    if (!letters && !ahead) return;
    const subs = [terminal.onRender?.(() => drawn++), terminal.onScroll?.(() => drawn++)];
    return () => subs.forEach((s) => s?.dispose());
  });

  interface Place { x: number; y: number; w: number; h: number; lines: SpotLine[] }
  const place = $derived.by((): Place | null => {
    void drawn;
    const buffer = terminal.buffer.active;
    if (buffer.viewportY !== buffer.baseY) return null;
    if (!letters || !view?.at) {
      return ahead ? placeOf([{ row: ahead.row, col: ahead.col, text: ahead.text }]) : null;
    }
    const row = rowOf(view.at, terminal.rows, terminal.cols,
      (r, col) => buffer.getLine(buffer.baseY + r)?.translateToString(false, 0, col) ?? '');
    return row === null ? null : placeOf(linesOf(letters, row, view.at));
  });

  function placeOf(lines: SpotLine[]): Place | null {
    const screen = terminal.element?.querySelector('.xterm-screen');
    if (!screen) return null;
    const [s, o] = [screen.getBoundingClientRect(), wrapper.getBoundingClientRect()];
    if (!s.width || !s.height) return null;
    return {
      x: s.left - o.left - wrapper.clientLeft, y: s.top - o.top - wrapper.clientTop,
      w: s.width / terminal.cols, h: s.height / terminal.rows, lines
    };
  }
</script>

{#if place}
  <div class="typing" data-testid="typing-at-cursor" aria-hidden="true"
    style:font-family={terminal.options.fontFamily} style:font-size="{terminal.options.fontSize}px" style:line-height="{place.h}px">
    {#each place.lines as line, i (i)}
      <span class="line" class:last={i === place.lines.length - 1}
        style:left="{place.x + line.col * place.w}px" style:top="{place.y + line.row * place.h}px" style:height="{place.h}px"
        >{#each line.text as ch}<i style:width="{place.w}px">{ch}</i>{/each}</span>
    {/each}
  </div>
{/if}

<style>
  .typing { position: absolute; inset: 0; z-index: 4; overflow: hidden; pointer-events: none; }
  .line {
    position: absolute;
    display: flex;
    white-space: pre;
    background: var(--pty-bg);
    color: color-mix(in srgb, var(--pty-fg) 72%, var(--pty-bg));
  }
  /* Behind the last letter: where the next one goes. */
  .last { padding-right: 2px; border-right: 2px solid var(--pty-fg); }
  i { font-style: normal; text-align: center; box-shadow: inset 0 -1px 0 0 currentColor; }
</style>
