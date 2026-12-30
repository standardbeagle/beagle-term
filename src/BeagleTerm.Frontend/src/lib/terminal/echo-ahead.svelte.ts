/** Echo prediction (echo-prediction.ts) on a terminal of this window. */
import { flushSync } from 'svelte';
import type { Terminal } from '@xterm/xterm';
import { EchoPrediction, type EchoLetters, type EchoScreen } from './echo-prediction';

export interface EchoAhead {
  /** What to draw over the terminal now. */
  readonly letters: EchoLetters | null;
  typed(data: string): void;
  dispose(): void;
}

export function echoAheadOf(terminal: Terminal): EchoAhead {
  const prediction = new EchoPrediction();
  let letters = $state.raw<EchoLetters | null>(null);
  let timer: ReturnType<typeof setTimeout> | undefined;

  const screen: EchoScreen = {
    get cols() { return terminal.cols; },
    get rows() { return terminal.rows; },
    get row() { return terminal.buffer.active.cursorY; },
    get col() { return terminal.buffer.active.cursorX; },
    get scrolled() { return terminal.buffer.active.baseY; },
    wrapped(row) { return terminal.buffer.active.getLine(terminal.buffer.active.baseY + row)?.isWrapped ?? false; },
    letterAt(row, col) {
      const buffer = terminal.buffer.active;
      return buffer.getLine(buffer.baseY + row)?.getCell(col)?.getChars() || ' ';
    }
  };

  function show() {
    clearTimeout(timer);
    const now = performance.now();
    const again = prediction.tick(now);
    if (again !== null) timer = setTimeout(show, Math.max(1, again - now));
    const next = prediction.letters(screen);
    if (next === letters || (next && letters && next.row === letters.row && next.col === letters.col && next.text === letters.text)) return;
    letters = next;
    // Called from the terminal's own events and from a timer, outside any Svelte event (flush-sync rule).
    flushSync();
  }

  const subs = [
    terminal.onWriteParsed(() => { prediction.drawn(screen, performance.now()); show(); }),
    // Another size moves every line.
    terminal.onResize(() => { prediction.forget(); show(); }),
    terminal.buffer.onBufferChange(() => { prediction.forget(); show(); })
  ];

  return {
    get letters() { return letters; },
    typed(data) { prediction.typed(data, screen, performance.now()); show(); },
    dispose() { clearTimeout(timer); for (const s of subs) s.dispose(); }
  };
}
