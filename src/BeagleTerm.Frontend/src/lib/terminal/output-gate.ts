/**
 * How quickly a terminal's output reaches its emulator, decided by whether anyone is looking at it.
 *
 * Every live terminal used to write every chunk into xterm the moment it arrived, whether it had
 * the keyboard, sat in a split beside the one that did, or was parked in a hidden tab or on a
 * background desktop. Parsing is main-thread work, and on a 4-core tablet showing two Claude
 * sessions and six `htop`s it was work done for terminals nobody could see, in the same thread
 * that has to run the keystroke handler and parse the echo coming back for it. The user reported
 * it as "typing is lagging like hell". Four modes now:
 *
 * - `live` — the terminal has the keyboard (or was typed into a moment ago). Written at once,
 *   exactly as before: its echo is the latency the user feels.
 * - `visible` — on screen, not focused. Coalesced into one write per {@link VISIBLE_FLUSH_MS}
 *   (about a frame; nothing renders faster than that anyway), and per {@link TYPING_FLUSH_MS}
 *   while the user is typing elsewhere, so a split `htop` redraws ten times a second instead of
 *   competing with every keystroke.
 * - `hidden` — not on screen (parked tab, collapsed block, background desktop, minimised window).
 *   Held and written in one batch every {@link HIDDEN_FLUSH_MS} (deferred while the user types, up
 *   to {@link HIDDEN_MAX_DEFER_MS}), so a query a program sends while hidden is still answered
 *   within about a second and scrollback stays whole. A hidden terminal that holds more than
 *   {@link HIDDEN_HOLD_CAP_BYTES} stops holding: what it had is discarded, everything after it is
 *   discarded too, and when it is next seen it asks the daemon for its screen (`resync`) — the
 *   remedy every other lost-bytes path already uses (AGENTS.md: "A terminal that missed bytes is
 *   repainted from the daemon's screen").
 * - `resting` — on screen, behind the lock screen. Written once a second like a hidden one, but never discarded: the
 *   user left it on show, and expects all of its scrollback back. More than the cap is written at once instead.
 *
 * Flow control is unchanged in meaning: a written chunk is acknowledged when xterm has parsed it
 * (the caller's `write`), and a discarded one is acknowledged at once (`discard`), so a hidden
 * program is never stalled by the daemon's credit window for output the window chose not to parse.
 * The hold cap sits below that window (512 KB) for the same reason.
 *
 * Pure: timers and the typing signal are injected, so the scheduling is unit-tested without a DOM.
 */

export type OutputGateMode = 'live' | 'visible' | 'hidden' | 'resting';

export const VISIBLE_FLUSH_MS = 16;
export const TYPING_FLUSH_MS = 100;
export const HIDDEN_FLUSH_MS = 1000;
/** Below the five seconds after which the session server answers a program's question itself (TerminalQuestions.WindowReplies). */
export const HIDDEN_MAX_DEFER_MS = 4000;
export const HIDDEN_HOLD_CAP_BYTES = 256 * 1024;

export interface OutputGateTimers {
  set(fn: () => void, ms: number): unknown;
  clear(handle: unknown): void;
}

/** One output frame: its bytes, and the number the session server gave it (none for a repaint). */
export interface OutputChunk {
  data: Uint8Array;
  seq?: number;
}

export interface OutputGateDeps {
  /**
   * Into the emulator, in order. The caller acknowledges these bytes when they have been parsed. The frames stay apart: a
   * terminal's reply names the frame that asked for it (question-answers.ts).
   */
  write(chunks: OutputChunk[]): void;
  /** Bytes dropped without parsing: acknowledge them so the daemon's window does not fill. */
  discard(bytes: number): void;
  /** The terminal missed output and is visible again: repaint it from the daemon's screen. */
  resync(): void;
  /** Whether the user is typing anywhere (input-activity.ts). */
  isTyping(): boolean;
  now?(): number;
  timers?: OutputGateTimers;
}

export interface OutputGateOptions {
  visibleFlushMs?: number;
  typingFlushMs?: number;
  hiddenFlushMs?: number;
  hiddenMaxDeferMs?: number;
  holdCapBytes?: number;
}

export interface OutputGate {
  push(data: Uint8Array, seq?: number): void;
  setMode(mode: OutputGateMode): void;
  readonly mode: OutputGateMode;
  /** Bytes held and not yet written. */
  readonly held: number;
  /** A hidden terminal overflowed its hold and is waiting to be seen to resync. */
  readonly lost: boolean;
  /** Write everything held now. */
  flush(): void;
  /**
   * Forget everything held, without acknowledging it — the terminal is being reset and re-attached
   * (a resync), which starts a fresh flow-control window.
   */
  reset(): void;
  /**
   * Nothing more will be gated (the process exited): writes what is held, passes everything after
   * straight through, and says whether output was skipped (there is no screen left to resync from).
   */
  end(): boolean;
  dispose(): void;
}

const browserTimers: OutputGateTimers = {
  set: (fn, ms) => setTimeout(fn, ms),
  clear: (handle) => clearTimeout(handle as ReturnType<typeof setTimeout>)
};

export function createOutputGate(deps: OutputGateDeps, options: OutputGateOptions = {}): OutputGate {
  const timers = deps.timers ?? browserTimers;
  const now = deps.now ?? (() => (typeof performance !== 'undefined' ? performance.now() : Date.now()));
  const visibleFlushMs = options.visibleFlushMs ?? VISIBLE_FLUSH_MS;
  const typingFlushMs = options.typingFlushMs ?? TYPING_FLUSH_MS;
  const hiddenFlushMs = options.hiddenFlushMs ?? HIDDEN_FLUSH_MS;
  const hiddenMaxDeferMs = options.hiddenMaxDeferMs ?? HIDDEN_MAX_DEFER_MS;
  const holdCap = options.holdCapBytes ?? HIDDEN_HOLD_CAP_BYTES;

  let mode: OutputGateMode = 'live';
  let chunks: OutputChunk[] = [];
  let held = 0;
  let heldSince = 0;
  let lost = false;
  let ended = false;
  let disposed = false;
  let timer: unknown = null;

  function cancel() {
    if (timer === null) return;
    timers.clear(timer);
    timer = null;
  }

  function flush() {
    cancel();
    if (held === 0) return;
    const written = chunks;
    chunks = [];
    held = 0;
    deps.write(written);
  }

  function dropHeld(acknowledge: boolean) {
    const bytes = held;
    chunks = [];
    held = 0;
    if (acknowledge && bytes > 0) deps.discard(bytes);
  }

  function arm(ms: number) {
    if (timer !== null || disposed) return;
    timer = timers.set(onTimer, ms);
  }

  function onTimer() {
    timer = null;
    if (disposed || held === 0) return;
    if (mode === 'hidden' && deps.isTyping() && now() - heldSince < hiddenMaxDeferMs) {
      arm(hiddenFlushMs / 2);
      return;
    }
    flush();
  }

  function schedule() {
    if (mode === 'visible') arm(deps.isTyping() ? typingFlushMs : visibleFlushMs);
    else if (mode === 'hidden' || mode === 'resting') arm(hiddenFlushMs);
  }

  return {
    push(data, seq) {
      if (disposed || data.length === 0) return;
      if (ended || mode === 'live') {
        // Anything held from an earlier mode goes first: order is the stream.
        if (held > 0) flush();
        deps.write([{ data, seq }]);
        return;
      }
      if (mode === 'hidden' && lost) {
        deps.discard(data.length);
        return;
      }
      if (held === 0) heldSince = now();
      chunks.push({ data, seq });
      held += data.length;
      if (mode === 'hidden' && held > holdCap) {
        cancel();
        dropHeld(true);
        lost = true;
        return;
      }
      if (mode === 'resting' && held > holdCap) {
        flush();
        return;
      }
      schedule();
    },
    setMode(next) {
      if (disposed || ended || next === mode) return;
      mode = next;
      cancel();
      if (next !== 'hidden' && lost) {
        lost = false;
        dropHeld(true);
        deps.resync();
        return;
      }
      if (next === 'hidden') {
        if (held > 0) arm(hiddenFlushMs);
        return;
      }
      // Seen again, or focused: show what it has at once.
      flush();
    },
    get mode() {
      return mode;
    },
    get held() {
      return held;
    },
    get lost() {
      return lost;
    },
    flush,
    reset() {
      cancel();
      dropHeld(false);
      lost = false;
    },
    end() {
      if (ended) return false;
      const wasLost = lost;
      flush();
      lost = false;
      ended = true;
      mode = 'live';
      return wasLost;
    },
    dispose() {
      disposed = true;
      cancel();
      chunks = [];
      held = 0;
    }
  };
}
