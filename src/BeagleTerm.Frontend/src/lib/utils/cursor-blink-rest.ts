/**
 * A terminal's cursor blinks while someone is typing into it, and rests (a still block) a while after the last
 * key. xterm blinks with its own timer and redraws the cursor on every phase, so a focused terminal left alone
 * for an hour kept the page's renderer and the GPU process drawing twice a second for that hour. Pure (no xterm
 * import, AGENTS.md), so it is tested without a terminal.
 */
export const CURSOR_BLINK_REST_MS = 10_000;

/** What of the terminal's options the controller touches. */
export interface BlinkOptions {
  cursorBlink?: boolean;
  /** A read-only terminal draws an underline and never blinks (InlinePtyTerminal): left alone here. */
  cursorStyle?: string;
}

export function cursorBlinkRest(options: BlinkOptions, restMs = CURSOR_BLINK_REST_MS) {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const rest = () => {
    timer = undefined;
    if (options.cursorBlink) options.cursorBlink = false;
  };
  return {
    /** A key, a paste, a focus: blink again, and rest `restMs` after the last of them. */
    wake() {
      if (options.cursorStyle === 'underline') return;
      if (!options.cursorBlink) options.cursorBlink = true;
      if (timer !== undefined) clearTimeout(timer);
      timer = setTimeout(rest, restMs);
    },
    dispose() {
      if (timer !== undefined) clearTimeout(timer);
      timer = undefined;
    },
  };
}
