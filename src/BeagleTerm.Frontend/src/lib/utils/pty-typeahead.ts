/**
 * Keystrokes typed into an inline terminal before its process exists.
 *
 * A spawned block draws its terminal, takes focus and shows its Stop button while the spawn is
 * still on its way to the daemon — over SSH that is a round trip to the remote host, often a second
 * or more. Input was only sent once `process:spawned` had named the process, so whatever the user
 * typed in that window was dropped without a trace: the shell came up at an empty prompt, and a
 * command typed straight after `/x bash` simply never ran. A real terminal keeps typeahead; so does
 * this, and hands it over in order the moment the process is known.
 *
 * Bounded: past `max` characters the rest is not kept (a paste into a terminal that never starts is
 * not worth unbounded memory), and `take` says so.
 */
export const PTY_TYPEAHEAD_MAX_CHARS = 16_384;

export interface PtyTypeahead {
  /** Keep `data` for the process to come. */
  hold(data: string): void;
  /**
   * Keep `data` AHEAD of what is held: keys an earlier block for the same process held before it
   * unmounted mid-start (center-focus hand-over) were typed before anything typed here.
   */
  prepend(data: string): void;
  /** What is held, without taking it (the hand-over reads it on teardown). */
  peek(): string;
  /** Everything held, in order, and whether any of it had to be dropped; empties the buffer. */
  take(): { data: string; dropped: boolean };
}

export function createPtyTypeahead(max = PTY_TYPEAHEAD_MAX_CHARS): PtyTypeahead {
  let held = '';
  let dropped = false;
  return {
    hold(data) {
      const room = max - held.length;
      if (data.length > room) dropped = true;
      if (room > 0) held += data.slice(0, room);
    },
    prepend(data) {
      const all = data + held;
      if (all.length > max) dropped = true;
      held = all.slice(0, max);
    },
    peek() {
      return held;
    },
    take() {
      const out = { data: held, dropped };
      held = '';
      dropped = false;
      return out;
    }
  };
}
