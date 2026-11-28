/**
 * Search sources for the go-to overlay: everything it can find besides terminals.
 *
 * The overlay's own list (terminals, by state) stays first and unchanged — it is the glance-and-
 * route loop the overlay exists for. Sources add SECTIONS below it: code symbols and content in
 * the current project, commands that open project panels, and whatever a plugin registers. Built-in
 * and plugin sources go through the same registry; nothing in the overlay names a source.
 *
 * A source returns DATA: hits whose `activate` says where to go (a file at a line, a panel, or a
 * plugin's own callback). The host performs it (`search-activate.ts`), so a source never reaches
 * for a desktop, an overlay or a session — the same rule as widgets never choosing a session.
 */

/** The project the active desktop is standing in, as `code-project.ts` resolved it. */
export interface SearchProject {
  desktopId: string;
  sessionManagerId: string;
  root: string;
  /** The process whose session the project was resolved from: opened files go through it. */
  ownerProcessId: string | null;
  /** The remote host's label, absent for a local session. */
  hostLabel?: string;
}

export interface SearchContext {
  query: string;
  project: SearchProject | null;
  /** Aborted when the query changes or the overlay closes. */
  signal: AbortSignal;
}

export type SearchActivate =
  /** A file on the project's host; a relative path is relative to the project root. */
  | { to: 'file'; path: string; line?: number; column?: number }
  /** A widget panel on the project's binding. */
  | { to: 'panel'; kind: string; args?: Record<string, string | number | boolean> | null }
  /** A plugin's own action. */
  | { to: 'call'; run: () => void };

export interface SearchHit {
  /** Unique across sources once prefixed by the source id; also the dedupe key within a source. */
  key: string;
  title: string;
  /** Where it is: a path:line, a container. */
  subtitle?: string;
  /** A line of context: the matching source line, a symbol's signature. */
  detail?: string;
  /** Short kind label: "function", "class", "text", "command". */
  badge?: string;
  /** 0..1, comparable across sources. */
  score: number;
  /** Absent for an informational row (a provider that is not installed): shown, never selected. */
  activate?: SearchActivate;
}

export interface SearchSource {
  id: string;
  label: string;
  /** 'builtin' or the registering plugin's name. */
  owner: string;
  /** Not asked below this many characters. Default 2. */
  minQueryLength?: number;
  /** Not asked when the active desktop has no code project. */
  requiresProject?: boolean;
  /** At most this many hits shown from it. Default {@link DEFAULT_PER_SOURCE}. */
  maxHits?: number;
  search(ctx: SearchContext): Promise<SearchHit[]> | SearchHit[];
}

export interface SearchSection {
  sourceId: string;
  label: string;
  hits: SearchHit[];
}

export const DEFAULT_PER_SOURCE = 6;
export const DEFAULT_TOTAL = 14;

// --- Registry ------------------------------------------------------------------------------------

const sources: SearchSource[] = [];
const listeners = new Set<() => void>();

/** Register a source; the returned function removes exactly this one. A duplicate id is refused. */
export function registerSearchSource(source: SearchSource): () => void {
  if (sources.some((s) => s.id === source.id)) {
    throw new Error(`Search source "${source.id}" is already registered.`);
  }
  sources.push(source);
  listeners.forEach((l) => l());
  return () => {
    const i = sources.indexOf(source);
    if (i >= 0) {
      sources.splice(i, 1);
      listeners.forEach((l) => l());
    }
  };
}

export function searchSources(): readonly SearchSource[] {
  return [...sources];
}

export function onSearchSourcesChange(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The sources that should be asked for this context. */
export function applicableSources(all: readonly SearchSource[], ctx: { query: string; project: SearchProject | null }): SearchSource[] {
  const q = ctx.query.trim();
  return all.filter((s) => q.length >= (s.minQueryLength ?? 2) && (!s.requiresProject || !!ctx.project));
}

// --- Merging -------------------------------------------------------------------------------------

/**
 * Rank and cap each source's hits and order the sections, so code results sit beside the terminal
 * list without drowning it: each source shows at most its cap, the whole tail at most `total`,
 * sections by their best hit (ties in registration order), informational rows last within their
 * section. Pure.
 */
export function mergeSections(
  results: ReadonlyArray<{ source: Pick<SearchSource, 'id' | 'label' | 'maxHits'>; hits: readonly SearchHit[] }>,
  opts: { perSource?: number; total?: number } = {}
): SearchSection[] {
  const total = opts.total ?? DEFAULT_TOTAL;
  const ranked = results.map(({ source, hits }, order) => {
    const byKey = new Map<string, SearchHit>();
    for (const h of hits) {
      const score = Number.isFinite(h.score) ? Math.min(1, Math.max(0, h.score)) : 0;
      const prev = byKey.get(h.key);
      if (!prev || score > prev.score) byKey.set(h.key, { ...h, score });
    }
    const sorted = [...byKey.values()]
      .map((h, i) => ({ h, i }))
      .sort((a, b) =>
        Number(!a.h.activate) - Number(!b.h.activate) || b.h.score - a.h.score || a.i - b.i)
      .map(({ h }) => h)
      .slice(0, source.maxHits ?? opts.perSource ?? DEFAULT_PER_SOURCE);
    const best = sorted.find((h) => h.activate)?.score ?? -1;
    return { section: { sourceId: source.id, label: source.label, hits: sorted }, best, order };
  }).filter((r) => r.section.hits.length > 0);

  ranked.sort((a, b) => b.best - a.best || a.order - b.order);

  let left = total;
  const out: SearchSection[] = [];
  for (const r of ranked) {
    if (left <= 0) break;
    const hits = r.section.hits.slice(0, left);
    left -= hits.length;
    out.push({ ...r.section, hits });
  }
  return out;
}

/**
 * Ask every applicable source, reporting each as it settles (`onUpdate` gets the merged sections
 * so far) — a slow semantic search never holds back a fast symbol lookup. A source that throws or
 * rejects contributes nothing; an aborted run reports nothing more.
 */
export async function runSearchSources(
  all: readonly SearchSource[],
  ctx: SearchContext,
  onUpdate: (sections: SearchSection[]) => void,
  opts: { perSource?: number; total?: number } = {}
): Promise<SearchSection[]> {
  const asked = applicableSources(all, ctx);
  const done = new Map<string, readonly SearchHit[]>();
  const merged = () =>
    mergeSections(asked.filter((s) => done.has(s.id)).map((s) => ({ source: s, hits: done.get(s.id)! })), opts);
  await Promise.all(asked.map(async (source) => {
    let hits: readonly SearchHit[] = [];
    try {
      hits = await source.search(ctx);
    } catch {
      hits = [];
    }
    if (ctx.signal.aborted) return;
    done.set(source.id, hits.map((h) => ({ ...h, key: `${source.id}:${h.key}` })));
    onUpdate(merged());
  }));
  return ctx.signal.aborted ? [] : merged();
}

/** Every word of the query is a prefix of some word in `text` — the command-name match. */
export function matchesWords(text: string, query: string): boolean {
  const words = text.toLowerCase().split(/[^a-z0-9]+/).filter(Boolean);
  const terms = query.toLowerCase().split(/\s+/).filter(Boolean);
  return terms.length > 0 && terms.every((t) => words.some((w) => w.startsWith(t)));
}
