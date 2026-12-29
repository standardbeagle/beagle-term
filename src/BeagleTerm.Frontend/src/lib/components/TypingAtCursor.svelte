<script lang="ts">
  /**
   * Letters the user typed that the program has not shown yet, at its cursor, dimmer and underlined. Drawn over the terminal and
   * never written into it, so the program's own drawing simply takes their place. Nothing is drawn where the place is not certain
   * (terminal/typing-spot.ts); the note in the header says it all, also to a screen reader.
   *
   * On a slow link they are drawn as they are typed (TypingQueue.ahead). On a Mosh host `ahead` does that instead, where
   * terminal/echo-prediction.ts expects them.
   */
  import { untrack } from 'svelte';
  import type { Terminal } from '@xterm/xterm';
  import type { EchoLetters } from '$lib/terminal/echo-prediction';
  import { lettersToDraw, linesOf, rowOf, type SpotLine } from '$lib/terminal/typing-spot';
  import { typingQueues } from '$lib/stores/typing-queues.svelte';

  /** The session server says that a letter was shown just before the letter itself arrives. What was drawn stays for so long at most. */
  const KEEP_MS = 100;

  interface Props {
    processId: string;
    terminal: Terminal;
    wrapper: HTMLElement;
    ahead?: EchoLetters | null;
    /** Everything typed so far is on the screen, the program's or drawn here. */
    onalldrawn?: () => void;
  }
  let { processId, terminal, wrapper, ahead = null, onalldrawn }: Props = $props();

  const view = $derived(typingQueues.viewOf(processId));
  const typed = $derived(typingQueues.aheadOf(processId));
  const at = $derived(view?.at ?? typed?.at ?? null);
  const letters = $derived((view ? lettersToDraw(view) : null) ?? (typed?.text || null));
  interface Place { x: number; y: number; w: number; h: number; lines: SpotLine[] }
  /** Drawn last, for as long as the terminal has not caught up with the word that moved or ended it. */
  let kept = $state.raw<Place | null>(null);
  /** Bumped when the terminal has drawn or scrolled: the place is looked up again. */
  let drawn = $state(0);
  $effect(() => {
    if (!letters && !ahead && !kept) return;
    const look = () => {
      drawn++;
      // With nothing on its way, the terminal has the last letter now.
      if (typed && !typed.text) kept = null;
    };
    const subs = [terminal.onRender?.(look), terminal.onScroll?.(look)];
    return () => subs.forEach((s) => s?.dispose());
  });

  const place = $derived.by((): Place | null => {
    void drawn;
    const buffer = terminal.buffer.active;
    if (buffer.viewportY !== buffer.baseY) return null;
    if (!letters || !at) {
      return ahead ? placeOf([{ row: ahead.row, col: ahead.col, text: ahead.text }]) : null;
    }
    const row = rowOf(at, terminal.rows, terminal.cols,
      (r, col) => buffer.getLine(buffer.baseY + r)?.translateToString(false, 0, col) ?? '');
    return row === null ? null : placeOf(linesOf(letters, row, at));
  });

  $effect(() => {
    if (place && typed) {
      kept = place;
      if (typed.all && typed.text) untrack(() => onalldrawn?.());
      return;
    }
    if (!typed) {
      kept = null;
      return;
    }
    const timer = setTimeout(() => { kept = null; }, KEEP_MS);
    return () => clearTimeout(timer);
  });
  const spot = $derived(place ?? (typed ? kept : null));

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

{#if spot}
  <div class="typing" data-testid="typing-at-cursor" aria-hidden="true"
    style:font-family={terminal.options.fontFamily} style:font-size="{terminal.options.fontSize}px" style:line-height="{spot.h}px">
    {#each spot.lines as line, i (i)}
      <span class="line" class:last={i === spot.lines.length - 1}
        style:left="{spot.x + line.col * spot.w}px" style:top="{spot.y + line.row * spot.h}px" style:height="{spot.h}px"
        >{#each line.text as ch}<i style:width="{spot.w}px">{ch}</i>{/each}</span>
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
