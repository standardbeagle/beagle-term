/**
 * How a widget panel re-derives its contents from the repository: which `git:*` method, with which
 * arguments, and how its reply becomes the shape the widget reads.
 *
 * Status, bisect and conflicts need nothing but the binding. The commit graph and blame are the
 * output of a command WITH arguments (how many commits, which file and lines), so a panel keeps
 * those arguments (`PanelArgs`) — read from the PowerShell object at spawn, persisted in the
 * attachment payload, and handed back here on restore. A panel with no arguments to give (a blame
 * whose object named no file) cannot refill, and so is not persisted.
 *
 * Pure: widget-panels.svelte.ts and the widgets themselves (auto-refresh) both call it.
 */
import type { WidgetKind } from '$lib/types';
import { normalizeStatusReply, type GitStatusReply } from '$lib/components/widgets/git-status';

export type PanelArgs = Record<string, string | number | boolean>;

export interface RefillRequest {
  method: string;
  params: Record<string, unknown>;
}

/** Kinds whose refill needs only the binding. */
const BINDING_ONLY: Partial<Record<WidgetKind, string>> = {
  gitStatus: 'git:statusRefresh',
  gitBisect: 'git:bisect:status',
  gitConflict: 'git:mergeState',
};

/** Kinds that can ever refill. A given panel may still lack the arguments to — see `refillRequest`. */
export function isRefillableKind(kind: WidgetKind): boolean {
  return kind in BINDING_ONLY || kind === 'gitDag' || kind === 'gitBlame' || kind === 'gitHistory';
}

const posInt = (v: unknown): number | null =>
  typeof v === 'number' && Number.isInteger(v) && v > 0 ? v : null;

/** The arguments a panel's contents were made with, read from its data. Null when it has none. */
export function panelArgs(kind: WidgetKind, data: Record<string, unknown>): PanelArgs | null {
  if (kind === 'gitDag') {
    const nodes = Array.isArray(data.Nodes) ? data.Nodes.length : 0;
    const count = posInt(data.Count) ?? (nodes > 0 ? nodes : null);
    if (count === null) return null;
    return { count: Math.min(count, 1000), all: data.All === true };
  }
  if (kind === 'gitHistory') {
    const args: PanelArgs = {};
    if (typeof data.requestedOnto === 'string' && data.requestedOnto) args.onto = data.requestedOnto;
    // A proposal that is on screen stays there through a refresh.
    if (typeof data.requestedProposal === 'string' && data.requestedProposal) args.proposal = data.requestedProposal;
    return Object.keys(args).length ? args : null;
  }
  if (kind === 'gitBlame') {
    if (typeof data.Path !== 'string' || !data.Path) return null;
    const args: PanelArgs = { path: data.Path };
    const start = posInt(data.StartLine);
    const end = posInt(data.EndLine);
    if (start !== null) args.startLine = start;
    if (end !== null && (start === null || end >= start)) args.endLine = end;
    return args;
  }
  return null;
}

/** The call that re-derives this panel, or null when it cannot. */
export function refillRequest(kind: WidgetKind, args: PanelArgs | null | undefined): RefillRequest | null {
  const bindingOnly = BINDING_ONLY[kind];
  if (bindingOnly) return { method: bindingOnly, params: {} };
  if (kind === 'gitDag') {
    const count = posInt(args?.count) ?? 50;
    return { method: 'git:dag', params: { count: Math.min(count, 1000), all: args?.all === true } };
  }
  if (kind === 'gitHistory') {
    // Without a base the host picks the main branch.
    const params: Record<string, unknown> = { remembers: true };
    if (typeof args?.onto === 'string' && args.onto) params.onto = args.onto;
    if (typeof args?.proposal === 'string' && args.proposal) params.proposal = args.proposal;
    return { method: 'git:historyPreview', params };
  }
  if (kind === 'gitBlame') {
    if (!args || typeof args.path !== 'string' || !args.path) return null;
    const params: Record<string, unknown> = { path: args.path };
    if (posInt(args.startLine) !== null) params.startLine = args.startLine;
    if (posInt(args.endLine) !== null) params.endLine = args.endLine;
    return { method: 'git:blame', params };
  }
  return null;
}

/** For a preview opened on a base: `pending` (`failed` when it could not be loaded) until `normalizeRefill` replaces it, and no proposal on screen. */
export function pointHistory(args: PanelArgs | null): Record<string, unknown> {
  return { requestedOnto: typeof args?.onto === 'string' ? args.onto : null, requestedProposal: null, pending: true };
}

/** `hash` → `Hash`: the RPC is camelCase, the widgets were written against the PowerShell object. */
function pascal(row: unknown): Record<string, unknown> {
  if (!row || typeof row !== 'object') return {};
  const out: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(row as Record<string, unknown>)) out[k.charAt(0).toUpperCase() + k.slice(1)] = v;
  return out;
}

const list = (v: unknown): unknown[] => (Array.isArray(v) ? v : []);

/**
 * A refill reply in the widget's shape. The arguments ride along in the data (as the PowerShell
 * object carries them), so a refilled panel can be refilled — and persisted — again.
 */
export function normalizeRefill(kind: WidgetKind, value: Record<string, unknown>, args?: PanelArgs | null): Record<string, unknown> {
  if (kind === 'gitStatus') return normalizeStatusReply(value as GitStatusReply);
  if (kind === 'gitDag') {
    return {
      Nodes: list(value.nodes).map(pascal),
      Edges: list(value.edges).map(pascal),
      MaxColumns: typeof value.maxColumns === 'number' ? value.maxColumns : 1,
      Count: posInt(args?.count) ?? 50,
      All: args?.all === true,
    };
  }
  if (kind === 'gitHistory') return {
    ...value,
    requestedOnto: typeof args?.onto === 'string' ? args.onto : null,
    ...(typeof args?.proposal === 'string' ? { requestedProposal: args.proposal } : {}),
  };
  if (kind === 'gitBlame') {
    const data: Record<string, unknown> = {
      Path: typeof value.path === 'string' ? value.path : (args?.path ?? ''),
      Lines: list(value.lines).map(pascal),
      // Author name → line count: the keys are names, never re-cased.
      Authors: value.authors && typeof value.authors === 'object' ? value.authors : {},
    };
    if (posInt(args?.startLine) !== null) data.StartLine = args!.startLine;
    if (posInt(args?.endLine) !== null) data.EndLine = args!.endLine;
    return data;
  }
  return value;
}
