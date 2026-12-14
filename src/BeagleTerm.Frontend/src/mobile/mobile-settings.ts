/**
 * The phone's own settings, kept on the device (localStorage): the quick replies offered beside an agent ("continue",
 * "yes", "stop"). They are this phone's, like its text size — nothing here reaches the computer until one is tapped,
 * and then it is typed into the agent's terminal at once, as the user's own words (`msg:send`, the respond scope).
 */

export const QUICK_REPLIES_KEY = 'beagle.mobile.quickReplies';
export const DEFAULT_QUICK_REPLIES: readonly string[] = ['continue', 'yes', 'stop'];
/** Bounds: a chip row a thumb can scan, and a reply short enough to be a chip. */
export const MAX_QUICK_REPLIES = 8;
export const MAX_QUICK_REPLY_CHARS = 80;

type KV = Pick<Storage, 'getItem' | 'setItem'>;

/** Trimmed, de-duplicated (case-insensitively), bounded; an empty list is allowed — the user removed them all. */
export function normalizeQuickReplies(raw: unknown): string[] {
  if (!Array.isArray(raw)) return [...DEFAULT_QUICK_REPLIES];
  const out: string[] = [];
  const seen = new Set<string>();
  for (const v of raw) {
    if (typeof v !== 'string') continue;
    const t = v.replace(/\s+/g, ' ').trim().slice(0, MAX_QUICK_REPLY_CHARS);
    if (!t || seen.has(t.toLowerCase())) continue;
    seen.add(t.toLowerCase());
    out.push(t);
    if (out.length >= MAX_QUICK_REPLIES) break;
  }
  return out;
}

export function loadQuickReplies(storage: KV | null = defaultStorage()): string[] {
  try {
    const raw = storage?.getItem(QUICK_REPLIES_KEY);
    return raw == null ? [...DEFAULT_QUICK_REPLIES] : normalizeQuickReplies(JSON.parse(raw));
  } catch {
    return [...DEFAULT_QUICK_REPLIES];
  }
}

export function saveQuickReplies(list: readonly string[], storage: KV | null = defaultStorage()): string[] {
  const next = normalizeQuickReplies(list);
  try {
    storage?.setItem(QUICK_REPLIES_KEY, JSON.stringify(next));
  } catch {
    // Not kept (private mode, full storage): this page still uses it.
  }
  return next;
}

function defaultStorage(): KV | null {
  try {
    return typeof localStorage === 'undefined' ? null : localStorage;
  } catch {
    return null;
  }
}
