/**
 * How the code-intelligence panels (Code Summary, Module Map) re-derive their contents, and what
 * arguments they carry across a restart. The counterpart of `widget-refill.ts` for git panels, and
 * registered beside it in `widget-panel-kinds.svelte.ts`.
 *
 * A panel's DATA is the normalised reply (`CodeSummary` / `CodeModuleGraph`) plus the arguments it
 * was made with, so a refilled panel can be persisted — and refilled — again.
 */
import type { PanelArgs, RefillRequest } from '$lib/stores/widget-refill';
import {
  normalizeModules, normalizeSummary, scopeOf, type CodeEdgeKind, type CodeModuleGraph, type CodeSummary
} from '$lib/stores/code-intel.svelte';

// A scope of "." (lci's root module) is the whole project: no argument at all.
const optPath = scopeOf;
const posInt = (v: unknown): number | null =>
  typeof v === 'number' && Number.isInteger(v) && v > 0 ? v : null;

// --- Code summary --------------------------------------------------------------------------------

export function codeSummaryRefill(args: PanelArgs | null): RefillRequest {
  const path = optPath(args?.path);
  return { method: 'code:summary', params: path ? { path } : {} };
}

export function codeSummaryArgs(data: Record<string, unknown>): PanelArgs | null {
  const path = optPath(data.path);
  return path ? { path } : null;
}

export function normalizeCodeSummaryData(value: Record<string, unknown>, args: PanelArgs | null): Record<string, unknown> {
  return { ...normalizeSummary(value, '', optPath(args?.path)) } as Record<string, unknown>;
}

/** The panel's data read back as a summary. Empty data (a restored panel not yet refilled) is null. */
export function readSummaryData(data: Record<string, unknown>): CodeSummary | null {
  if (!data || Object.keys(data).length === 0) return null;
  return normalizeSummary(data, '', optPath(data.path));
}

// --- Module map ----------------------------------------------------------------------------------

export const EDGE_KINDS: readonly CodeEdgeKind[] = ['import', 'call'];

export function parseKinds(v: unknown): CodeEdgeKind[] {
  const raw = typeof v === 'string' ? v.split(',') : Array.isArray(v) ? v : [];
  const out = EDGE_KINDS.filter((k) => raw.includes(k));
  return out.length ? out : [...EDGE_KINDS];
}

export function codeModulesRefill(args: PanelArgs | null): RefillRequest {
  const params: Record<string, unknown> = {};
  const depth = posInt(args?.depth);
  const path = optPath(args?.path);
  if (depth) params.depth = depth;
  if (path) params.path = path;
  // `kinds` is a DISPLAY filter and never sent: the graph is fetched whole so toggling a kind back
  // on is instant, and a restored panel's filter cannot hide edges it never fetched.
  return { method: 'code:modules', params };
}

export function codeModulesArgs(data: Record<string, unknown>): PanelArgs | null {
  const args: PanelArgs = {};
  const depth = posInt(data.depth);
  const path = optPath(data.path);
  if (depth) args.depth = depth;
  if (path) args.path = path;
  if (typeof data.kinds === 'string' && data.kinds) args.kinds = parseKinds(data.kinds).join(',');
  return Object.keys(args).length ? args : null;
}

export function normalizeCodeModulesData(value: Record<string, unknown>, args: PanelArgs | null): Record<string, unknown> {
  const graph = normalizeModules(value);
  const data: Record<string, unknown> = { ...graph };
  const depth = posInt(args?.depth);
  const path = optPath(args?.path);
  if (depth) data.depth = depth;
  if (path) data.path = path;
  if (args?.kinds !== undefined) data.kinds = parseKinds(args.kinds).join(',');
  return data;
}

export function readModulesData(data: Record<string, unknown>): (CodeModuleGraph & { depth: number | null; path: string | null }) | null {
  if (!data || Object.keys(data).length === 0) return null;
  return { ...normalizeModules(data), depth: posInt(data.depth), path: optPath(data.path) };
}

// --- Empty states --------------------------------------------------------------------------------

/**
 * What an `available: false` reply should say, as one quiet line and an optional hint. Never an
 * error: an absent provider is a fact about the host, and the user's next step is the hint.
 */
/**
 * The backend's reason CODES (`CodeIntelReasons`, the only reasons that cross the wire) as the line
 * shown. `hint` is the provider's or backend's own sentence and is shown beneath it.
 */
const REASON_TITLES: Record<string, (where: string) => string> = {
  noProvider: (w) => `No code intelligence provider is installed${w}.`,
  providerUnavailable: (w) => `Code intelligence is not available${w}.`,
  indexing: () => 'This project is still being indexed.',
  unsupported: () => 'The code intelligence provider here does not answer this.',
  unsupportedMode: () => 'The code intelligence provider here does not support this kind of search.',
  notIndexed: () => 'Nothing under this path is indexed.',
  providerDeclined: () => 'The code intelligence provider has no answer for this.',
  timeout: (w) => `Code intelligence did not answer${w}.`
};

/** True when a reason means "try again shortly" (the index is building) rather than "not here". */
export function isTransientReason(reason: string | undefined): boolean {
  return reason === 'indexing' || reason === 'timeout';
}

export function unavailableMessage(
  reply: { reason?: string; hint?: string } | null | undefined,
  hostLabel?: string | null
): { title: string; hint: string | null } {
  const where = hostLabel ? ` on ${hostLabel}` : '';
  const reason = reply?.reason?.trim() ?? '';
  const hint = reply?.hint?.trim() || null;
  const known = REASON_TITLES[reason];
  if (known) return { title: known(where), hint };
  // An unknown code is never shown raw; a provider's own sentence (it has spaces) is.
  if (reason && /\s/.test(reason)) return { title: reason, hint };
  // No usable reason: the hint, when there is one, becomes the line itself.
  return { title: hint ?? `Code intelligence is not available${where}.`, hint: null };
}
