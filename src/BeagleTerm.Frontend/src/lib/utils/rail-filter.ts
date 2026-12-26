/**
 * The rail's filter (spec v11 §5.2), kept pure: what the Desktops lens holds, flattened into one
 * list of candidates, and the ones a query matches, in the lens's own order, with the matched text
 * marked so the row can underline it.
 *
 * What it searches is what the rows SAY — names, commands, hosts, branches and state words — so a
 * match is always visible on the row it lists. Each candidate's phrases are either searched or only
 * shown: "not open here" and a desktop-name breadcrumb are shown and never searched, so typing
 * "web" lists the desktop named web and not every child under it, and a closed desktop that "was
 * working" is not listed for "working" (that word is about what runs now).
 *
 * Order is position order, never relevance (§4.1: rows are never re-sorted): each open desktop in
 * the user's order, followed by its own matching host notes and children; then the desktops of
 * other hosts that are not open here (by host, as "Not open here" lists them); then Closed here.
 * A child is listed on its own when it matches, whether or not its desktop does.
 */
import type { DesktopCloseSummary } from '$lib/stores/desktop-shared';
import type { HostActName, HostNote } from './connection-summary';
import {
  STATUS_WORD,
  aggregatePhrases,
  closedSummaryPhrases,
  lastFailurePhrases,
  type LeafStatus,
  type NodeAggregate,
  type RailNode
} from './rail-nodes';

// --- Sources -----------------------------------------------------------------------------------

/** An open desktop, as the rail knows it. */
export interface FilterOpenDesktop {
  id: string;
  name: string;
  /** Labels of the remote hosts it runs on (its host tags). */
  hosts: readonly string[];
  branch?: string | null;
  aggregate: NodeAggregate;
  /** Every child, not only the expanded or visible ones: the filter reaches folded rows too. */
  nodes: readonly RailNode[];
  /** Its host notes (§4.2): one per host that is not connected, in the tree's order. */
  notes: readonly { rowKey: string; hostKey: string; note: HostNote }[];
}

/** A desktop of another host that is not open here ("On devbox", §4.3). */
export interface FilterHostDesktop {
  id: string;
  name: string;
  processCount: number;
}

export interface FilterHostGroup {
  key: string;
  label: string;
  /** The host is not connected; its desktops are the last listing it gave. */
  stale: boolean;
  /** Its desktops can be attached now. */
  attachable: boolean;
  desktops: readonly FilterHostDesktop[];
}

/** A desktop closed in this window (Closed here). */
export interface FilterClosedDesktop {
  id: string;
  name: string;
  closeSummary?: DesktopCloseSummary | null;
  processCount: number;
}

export interface FilterSources {
  open: readonly FilterOpenDesktop[];
  hostGroups: readonly FilterHostGroup[];
  closed: readonly FilterClosedDesktop[];
}

// --- Results -----------------------------------------------------------------------------------

/** What opening a result does. Data only: the rail performs it. */
export type FilterTarget =
  | { to: 'desktop'; desktopId: string }
  | { to: 'node'; node: RailNode }
  | { to: 'host-note'; desktopId: string; hostKey: string; note: HostNote }
  | { to: 'host-desktop'; hostKey: string; desktopId: string; attachable: boolean; stale: boolean }
  | { to: 'closed'; desktopId: string };

/** A run of text and the [start, end) spans of it the query matched. */
export interface MarkedText {
  text: string;
  marks: readonly (readonly [number, number])[];
}

export interface FilterResult {
  /** The row key: `filter:` + what it lists. Unique across the list. */
  key: string;
  target: FilterTarget;
  title: MarkedText;
  /** The meta line's phrases, in order. */
  meta: MarkedText[];
  /** The desktop a child, a note or a turn belongs to; null for a desktop. */
  crumb: string | null;
  /** A child's state, for its orb; absent for rows that are not live work. */
  status?: LeafStatus;
  /** What Enter does, as the accessible name says it. */
  verb: string | null;
}

// --- Query -------------------------------------------------------------------------------------

/** The query's terms: whitespace-separated, lowercased. Empty when there is nothing to filter by. */
export function filterTerms(query: string): string[] {
  return query.trim().toLowerCase().split(/\s+/).filter(Boolean);
}

/** Every [start, end) span of `text` that one of `terms` matches, merged and in order. */
export function markText(text: string, terms: readonly string[]): MarkedText {
  const lower = text.toLowerCase();
  // A character whose lowercase form has another length (rare: "İ") would put every later span in
  // the wrong place. Matching still works on the lowercased text; only the underline is given up.
  if (lower.length !== text.length) return { text, marks: [] };
  const spans: [number, number][] = [];
  for (const term of terms) {
    let at = lower.indexOf(term);
    while (at >= 0) {
      spans.push([at, at + term.length]);
      at = lower.indexOf(term, at + 1);
    }
  }
  spans.sort((a, b) => a[0] - b[0] || a[1] - b[1]);
  const merged: [number, number][] = [];
  for (const s of spans) {
    const last = merged.at(-1);
    if (last && s[0] <= last[1]) last[1] = Math.max(last[1], s[1]);
    else merged.push([s[0], s[1]]);
  }
  return { text, marks: merged };
}

/** Splits a marked text into plain and matched pieces, for rendering. */
export function markedPieces(t: MarkedText): { text: string; hit: boolean }[] {
  const out: { text: string; hit: boolean }[] = [];
  let at = 0;
  for (const [s, e] of t.marks) {
    if (s > at) out.push({ text: t.text.slice(at, s), hit: false });
    out.push({ text: t.text.slice(s, e), hit: true });
    at = e;
  }
  if (at < t.text.length) out.push({ text: t.text.slice(at), hit: false });
  return out;
}

// --- Candidates --------------------------------------------------------------------------------

interface Phrase {
  text: string;
  searched: boolean;
}

interface Candidate {
  key: string;
  target: FilterTarget;
  title: string;
  meta: Phrase[];
  crumb: string | null;
  status?: LeafStatus;
  verb: string | null;
}

const said = (text: string | null | undefined): Phrase | null => (text ? { text, searched: true } : null);
const shown = (text: string | null | undefined): Phrase | null => (text ? { text, searched: false } : null);
const phrases = (...p: (Phrase | null)[]): Phrase[] => p.filter((x): x is Phrase => x !== null);

const NOTE_VERB: Record<HostActName, string> = {
  reconnect: 'reconnect',
  'reconnect-now': 'reconnect now',
  cancel: 'cancel',
  diagnose: 'diagnose',
  'copy-command': 'copy the command',
  install: 'install what is missing',
  'open-ssh': 'open a plain SSH terminal',
  'open-psremote': 'use PowerShell remoting',
  'send-helper': 'send the helper and connect',
  'plain-ssh': 'open a plain SSH terminal',
  'new-desktop': 'open a new desktop there',
  disconnect: 'disconnect',
  connect: 'connect'
};

function nodeCandidate(desktop: FilterOpenDesktop, n: RailNode): Candidate {
  return {
    key: `filter:${n.key}`,
    target: { to: 'node', node: n },
    title: n.title,
    meta: phrases(
      said(STATUS_WORD[n.status]),
      ...lastFailurePhrases(n).map(said),
      said(n.detail),
      said(n.hostLabel ? `on ${n.hostLabel}` : null)
    ),
    crumb: desktop.name,
    status: n.status,
    verb: 'open'
  };
}

/** The lens flattened, in position order, before any query. */
export function filterCandidates(src: FilterSources): Candidate[] {
  const out: Candidate[] = [];
  for (const d of src.open) {
    out.push({
      key: `filter:desktop:${d.id}`,
      target: { to: 'desktop', desktopId: d.id },
      title: d.name,
      // `idle` is the row's word for nothing happening: no reason for a typed letter to match it.
      meta: phrases(...d.hosts.map(said), said(d.branch), ...aggregatePhrases(d.aggregate).filter((p) => p !== 'idle').map(said)),
      crumb: null,
      verb: 'open'
    });
    for (const n of d.notes) {
      const [first, ...rest] = n.note.phrases;
      const primary = n.note.acts[0];
      out.push({
        key: `filter:${n.rowKey}`,
        target: { to: 'host-note', desktopId: d.id, hostKey: n.hostKey, note: n.note },
        title: first ?? '',
        meta: phrases(...rest.map(said), said(n.note.message)),
        crumb: d.name,
        verb: primary && !primary.disabled ? NOTE_VERB[primary.act] : null
      });
    }
    for (const n of d.nodes) out.push(nodeCandidate(d, n));
  }
  for (const g of src.hostGroups) {
    for (const hd of g.desktops) {
      out.push({
        key: `filter:on:${g.key}:${hd.id}`,
        target: { to: 'host-desktop', hostKey: g.key, desktopId: hd.id, attachable: g.attachable, stale: g.stale },
        title: hd.name,
        meta: phrases(
          shown('not open here'),
          said(`on ${g.label}`),
          shown(g.stale ? `${g.label} not connected` : null)
        ),
        crumb: null,
        verb: g.attachable ? 'attach' : g.stale ? 'reconnect' : null
      });
    }
  }
  for (const c of src.closed) {
    const was = closedSummaryPhrases(c.closeSummary);
    out.push({
      key: `filter:closed:${c.id}`,
      target: { to: 'closed', desktopId: c.id },
      title: c.name,
      meta: phrases(said('closed here'), ...was.map(shown)),
      crumb: null,
      verb: 'reattach'
    });
  }
  return out;
}

/**
 * The results for a query: every candidate each of whose terms appears in its title or a searched
 * phrase, in position order, with every searched occurrence marked. Null when the query is empty
 * (nothing is being filtered; the lens shows itself).
 */
export function filterResults(src: FilterSources, query: string): FilterResult[] | null {
  const terms = filterTerms(query);
  if (terms.length === 0) return null;
  const out: FilterResult[] = [];
  for (const c of filterCandidates(src)) {
    const haystack = [c.title, ...c.meta.filter((p) => p.searched).map((p) => p.text)].map((t) => t.toLowerCase());
    if (!terms.every((t) => haystack.some((h) => h.includes(t)))) continue;
    out.push({
      key: c.key,
      target: c.target,
      title: markText(c.title, terms),
      meta: c.meta.map((p) => (p.searched ? markText(p.text, terms) : { text: p.text, marks: [] })),
      crumb: c.crumb,
      ...(c.status ? { status: c.status } : {}),
      verb: c.verb
    });
  }
  return out;
}

/** "vite dev, working, in web. Enter to open." (§5.3: the name says what Enter does). */
export function filterResultAccessibleName(r: FilterResult): string {
  const parts = [r.title.text, ...r.meta.map((m) => m.text), r.crumb ? `in ${r.crumb}` : null].filter(Boolean);
  return `${parts.join(', ')}.${r.verb ? ` Enter to ${r.verb}.` : ''}`;
}

/** The section line's words and the live region's: "Matching "dev"" and "3 matches". */
export function matchCountText(n: number, query: string): string {
  const q = query.trim();
  if (n === 0) return `Nothing matches "${q}".`;
  return `${n} ${n === 1 ? 'match' : 'matches'} for "${q}".`;
}
