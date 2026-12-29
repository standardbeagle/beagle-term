/** Echo prediction (echo-prediction.ts) on a terminal of this window. */
import { flushSync } from 'svelte';
import type { Terminal } from '@xterm/xterm';
import type { Shows } from './typing-queue';
import { EchoPrediction, type EchoLetters, type EchoScreen } from './echo-prediction';

export interface EchoAhead {
  /** What to draw over the terminal now. */
  readonly letters: EchoLetters | null;
  /** Call it before it is sent. True: it is drawn, so the user need not wait for its echo. */
  typed(data: string): boolean;
  dispose(): void;
}

/** `shows`: what a letter typed now would show, as the session server has said. */
export function echoAheadOf(terminal: Terminal, shows: () => Shows): EchoAhead {
  const prediction = new EchoPrediction();
  let letters = $state.raw<EchoLetters | null>(null);
  let timer: ReturnType<typeof setTimeout> | undefined;

  const screen: EchoScreen = {
    get cols() { return terminal.cols; },
    get row() { return terminal.buffer.active.cursorY; },
    get col() { return terminal.buffer.active.cursorX; },
    get scrolled() { return terminal.buffer.active.baseY; },
    letterAt(row, col) {
      const buffer = terminal.buffer.active;
      return buffer.getLine(buffer.baseY + row)?.getCell(col)?.getChars() || ' ';
    }
  };

  function show() {
    clearTimeout(timer);
    const now = performance.now();
    prediction.closed(shows());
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
    typed(data) {
      const before = letters?.text.length ?? 0;
      prediction.typed(data, screen, performance.now(), shows());
      show();
      return (letters?.text.length ?? 0) > before;
    },
    dispose() { clearTimeout(timer); for (const s of subs) s.dispose(); }
  };
}
