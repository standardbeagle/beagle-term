/**
 * What the calls of an `/acp` chat brought, as its host sends it once per call (`acp:callResult`): what a command printed,
 * what an edit changed, the plan that was handed over. The host bounds each; this bounds how many a window keeps.
 */
import type { AcpFileChange } from './acp-chat-state.svelte';

export interface AcpCallResult {
  output?: string;
  /** Characters the host left out of the middle of the output. */
  omitted: number;
  /** Only the lines around each change. `cut`: there was more to it. */
  changes: (AcpFileChange & { cut: boolean })[];
  plan?: { text: string; cut: boolean };
}

/** All a chat's results together, in characters: the oldest go first. */
const MAX_CHARS = 8_000_000;

type Raw = Record<string, unknown>;
const isRaw = (v: unknown): v is Raw => typeof v === 'object' && v !== null;

/** Reads one off the wire; null when it says nothing that can be shown. */
export function readCallResult(raw: unknown): { id: string; result: Partial<AcpCallResult> } | null {
  if (!isRaw(raw) || typeof raw.id !== 'string' || !raw.id) return null;
  const result: Partial<AcpCallResult> = {};
  if (typeof raw.output === 'string') {
    result.output = raw.output;
    result.omitted = typeof raw.omitted === 'number' ? raw.omitted : 0;
  }
  if (Array.isArray(raw.changes)) {
    result.changes = raw.changes.filter(isRaw).flatMap((c) => (typeof c.path === 'string' && typeof c.after === 'string'
      ? [{ path: c.path, before: typeof c.before === 'string' ? c.before : null, after: c.after, cut: c.cut === true }] : []));
  }
  if (isRaw(raw.plan) && typeof raw.plan.text === 'string') result.plan = { text: raw.plan.text, cut: raw.plan.cut === true };
  return Object.keys(result).length ? { id: raw.id, result } : null;
}

const sizeOf = (r: AcpCallResult) => (r.output?.length ?? 0) + (r.plan?.text.length ?? 0)
  + r.changes.reduce((n, c) => n + (c.before?.length ?? 0) + c.after.length, 0);

export function createAcpCallResults(maxChars = MAX_CHARS) {
  // In the order they came. Not reactive itself: `version` says that it changed.
  let byId = new Map<string, AcpCallResult>();
  let chars = 0;
  let version = $state(0);

  function trim() {
    for (const [id, result] of byId) {
      if (chars <= maxChars || byId.size === 1) break;
      byId.delete(id);
      chars -= sizeOf(result);
    }
  }

  return {
    get(id: string): AcpCallResult | undefined { void version; return byId.get(id); },
    /** Adds what is new of a call to what is known of it. */
    add(id: string, news: Partial<AcpCallResult>): void {
      const known = byId.get(id);
      const next: AcpCallResult = { omitted: 0, changes: [], ...known, ...news };
      chars += sizeOf(next) - (known ? sizeOf(known) : 0);
      byId.set(id, next);
      trim();
      version++;
    },
    /** The results of an older page of the chat: the first to go again when there is no room. */
    addOlder(older: { entries(): [string, AcpCallResult][] }): void {
      const now = byId;
      byId = new Map([...older.entries().filter(([id]) => !now.has(id)), ...now]);
      chars = [...byId.values()].reduce((n, r) => n + sizeOf(r), 0);
      trim();
      version++;
    },
    entries(): [string, AcpCallResult][] { return [...byId]; },
    clear(): void { byId = new Map(); chars = 0; version++; }
  };
}
