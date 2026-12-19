/**
 * Which question panel comes next: the one rule every question surface asks after the user answers,
 * dismisses or skips the question on screen (the window's queue, the notice column, the interview popup
 * through the queue, the phone's Needs you list). Pure and store-free, so the phone's bundle — which may
 * not load the window's post store — calls the same function the window does.
 *
 * A ROUND is one window's (or one phone page's) pass through what is asking. Skipping is UI state of
 * that round only: it is never stored as an answer, never sent to the agent that asked, and never marks
 * anything read — a skipped question stays open and keeps its attention everywhere. It only moves the
 * question to the back of this round's order.
 *
 * The order:
 *   1. questions not skipped this round, in the caller's priority order (the queue's: longest waiting
 *      first), preferring the same group (project) as the question that was on screen, starting from
 *      where that question stood and wrapping round;
 *   2. once none of those is left, the skipped ones, in the order they were skipped (the round cycles
 *      back to them);
 *   3. none at all: null — the caller says "All caught up".
 */

export interface RoundItem {
  key: string;
  /** What the inbox groups it under (a project's window key); same-group questions come first. */
  group?: string | null;
}

export interface RoundInput {
  /** The questions still asking now, in priority order. */
  items: readonly RoundItem[];
  /** Skipped this round, oldest skip first. Keys no longer asking are ignored. */
  skipped: readonly string[];
  /** The question that was on screen, which may be gone (answered or dismissed). */
  current: string | null;
  /** Its group, when it is gone and so no longer in `items`. */
  currentGroup?: string | null;
  /** The priority order (keys) when `current` was last on screen: places a gone question. */
  previous?: readonly string[];
}

export interface RoundNext {
  /** The question to show next, or null when nothing is left. */
  key: string | null;
  /** The pick is a skipped question: the round came back round to what was skipped. */
  cycled: boolean;
}

/** This round's order: what was not skipped (priority order), then what was (skip order). */
export function roundOrder(keys: readonly string[], skipped: readonly string[]): string[] {
  const live = new Set(keys);
  const skip = new Set(skipped);
  const back: string[] = [];
  const seen = new Set<string>();
  for (const k of skipped) {
    if (live.has(k) && !seen.has(k)) {
      seen.add(k);
      back.push(k);
    }
  }
  return [...keys.filter((k) => !skip.has(k)), ...back];
}

/** How many of `skipped` are still asking. */
export function skippedCount(keys: readonly string[], skipped: readonly string[]): number {
  const live = new Set(keys);
  return new Set(skipped.filter((k) => live.has(k))).size;
}

/** `skipped` with `key` moved to the back: what the Skip button records. */
export function withSkipped(skipped: readonly string[], key: string): string[] {
  return [...skipped.filter((k) => k !== key), key];
}

/**
 * The next active question after `current`. Call it after an answer or dismissal (current gone), or
 * after a skip (current already moved to the back of `skipped`).
 */
export function nextActiveQuestion(input: RoundInput): RoundNext {
  const { items, current } = input;
  const keys = items.map((i) => i.key);
  const skip = new Set(input.skipped);
  const fresh = items.filter((i) => !skip.has(i.key) && i.key !== current);

  if (fresh.length === 0) {
    const back = roundOrder(keys, input.skipped).filter((k) => skip.has(k) && k !== current);
    if (back.length) return { key: back[0], cycled: true };
    // The only one left is the one on screen (skipped alone, or simply still there).
    if (current && keys.includes(current)) return { key: current, cycled: skip.has(current) };
    return { key: null, cycled: false };
  }

  const group = (current && items.find((i) => i.key === current)?.group) ?? input.currentGroup ?? null;
  const same = group ? fresh.filter((i) => i.group === group) : [];
  const pool = same.length ? same : fresh;

  // Where `current` stands in the priority order now: its own place, or (gone) the place of the first
  // question that followed it and is still asking.
  let from = 0;
  const at = current ? keys.indexOf(current) : -1;
  if (at >= 0) from = at + 1;
  else if (current && input.previous) {
    const was = input.previous.indexOf(current);
    if (was >= 0) {
      from = keys.length;
      for (const k of input.previous.slice(was + 1)) {
        const i = keys.indexOf(k);
        if (i >= 0) {
          from = i;
          break;
        }
      }
    }
  }
  const rank = (k: string) => keys.indexOf(k);
  const ahead = pool.find((i) => rank(i.key) >= from);
  return { key: (ahead ?? pool[0]).key, cycled: false };
}
