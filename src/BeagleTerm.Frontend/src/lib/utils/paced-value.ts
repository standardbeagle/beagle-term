/**
 * Hands a value on at most once per interval, and not at all while nobody can see it. An agent chat's transcript
 * changes with every streamed chunk — dozens a second — and each change re-renders the panel's markdown and
 * re-lays it out; the reader cannot read faster than a few paints a second. Pure (no Svelte), so tested with fake
 * timers.
 *
 * - `push(value, urgent)`: the newest value. Applied at once when the interval since the last apply has passed (or
 *   `urgent`: a change that is not more of a stream — a new message, the end of a turn — is never held back);
 *   otherwise the newest is applied once when the interval ends. Values in between are dropped: only the latest
 *   matters.
 * - `configure({ intervalMs, visible })`: 0 means every value at once. While not visible nothing is applied and no
 *   timer runs; becoming visible applies the newest in one go.
 */
export interface Pacer<T> {
  push(value: T, urgent?: boolean): void;
  configure(options: { intervalMs: number; visible: boolean }): void;
  dispose(): void;
}

export function createPacer<T>(apply: (value: T) => void, now: () => number = () => Date.now()): Pacer<T> {
  let latest: T | undefined;
  let pending = false;
  let lastApplied = Number.NEGATIVE_INFINITY;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let intervalMs = 0;
  let visible = true;

  const clear = () => {
    if (timer !== undefined) clearTimeout(timer);
    timer = undefined;
  };
  const flush = () => {
    clear();
    if (!pending || !visible) return;
    pending = false;
    lastApplied = now();
    apply(latest as T);
  };
  const schedule = (urgent: boolean) => {
    if (!pending || !visible) return;
    const due = lastApplied + intervalMs;
    if (urgent || intervalMs <= 0 || now() >= due) flush();
    else timer ??= setTimeout(flush, due - now());
  };

  return {
    push(value, urgent = false) {
      latest = value;
      pending = true;
      schedule(urgent);
    },
    configure(options) {
      const wasVisible = visible;
      intervalMs = Math.max(0, options.intervalMs);
      visible = options.visible;
      if (!visible) clear();
      else if (!wasVisible) flush();
      else if (timer !== undefined && now() >= lastApplied + intervalMs) flush();
    },
    dispose: clear,
  };
}
