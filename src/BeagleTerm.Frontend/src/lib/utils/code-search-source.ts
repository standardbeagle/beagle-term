/**
 * The built-in search sources over code intelligence: symbols and content hits in the active
 * desktop's project, and commands that open the project's panels. Registered through the same
 * `registerSearchSource` a plugin uses.
 */
import {
  codeIntelStore, createCodeIntelClient, relativeToProject, sameCodeTarget,
  type CodeIntelClient, type CodeSearchHit, type CodeSymbol, type CodeTarget
} from '$lib/stores/code-intel.svelte';
import { unavailableMessage } from '$lib/components/widgets/code-panels';
import {
  matchesWords, registerSearchSource, type SearchContext, type SearchHit, type SearchSource
} from './search-sources';
import { createFleetCommandSource } from './fleet-search-source';

const SYMBOL_MAX = 8;
const CONTENT_MAX = 8;

/** Where words start in an identifier: after a separator, and at each camelCase hump. */
function wordStarts(name: string): number[] {
  const out: number[] = [];
  for (let i = 1; i < name.length; i++) {
    const prev = name[i - 1];
    const c = name[i];
    if (/[_\-.:/\s]/.test(prev) && !/[_\-.:/\s]/.test(c)) out.push(i);
    else if (/[A-Z]/.test(c) && /[a-z0-9]/.test(prev)) out.push(i);
  }
  return out;
}

/**
 * How well a symbol name answers a query, 0..1. Exact beats prefix beats a word-boundary match
 * (`Store` in `createWidgetStore`) beats a bare substring; a provider's fuzzy match that contains
 * none of it ranks below all of them. Case-insensitive, but an exact-case hit edges ahead.
 */
export function scoreSymbol(name: string, query: string): number {
  const q = query.trim();
  if (!q) return 0;
  const n = name.toLowerCase();
  const ql = q.toLowerCase();
  const caseBonus = name.includes(q) ? 0.02 : 0;
  if (n === ql) return Math.min(1, 0.98 + caseBonus);
  if (n.startsWith(ql)) return 0.88 + caseBonus - Math.min(0.08, (n.length - ql.length) * 0.004);
  if (wordStarts(name).some((i) => n.startsWith(ql, i))) return 0.78 + caseBonus;
  if (n.includes(ql)) return 0.68 + caseBonus;
  return 0.55;
}

/**
 * A content hit's score: below a good symbol match, ordered by the provider's own score when it
 * gave one (assumed 0..1, else squashed), else by its order. A hit on a symbol's own line that
 * the provider tagged with the symbol gets the symbol's score instead.
 */
export function scoreContent(hit: CodeSearchHit, index: number, query: string): number {
  if (hit.symbol) return Math.max(0.5, scoreSymbol(hit.symbol, query) - 0.05);
  const provider = typeof hit.score === 'number'
    ? (hit.score <= 1 ? hit.score : 1 - 1 / (1 + hit.score))
    : null;
  const base = provider === null ? 0.6 - index * 0.01 : 0.45 + provider * 0.25;
  return Math.max(0.3, Math.min(0.7, base));
}

export function symbolHit(root: string, s: CodeSymbol, query: string): SearchHit {
  const rel = relativeToProject(root, s.path);
  return {
    key: `${s.path}:${s.line}`,
    title: s.name,
    subtitle: `${rel}:${s.line}`,
    detail: s.container,
    badge: s.kind,
    score: scoreSymbol(s.name, query),
    activate: { to: 'file', path: s.path, line: s.line }
  };
}

export function contentHit(root: string, h: CodeSearchHit, index: number, query: string): SearchHit {
  const rel = relativeToProject(root, h.path);
  return {
    key: `${h.path}:${h.line}`,
    title: h.symbol ?? (h.preview.trim() || rel),
    subtitle: `${rel}:${h.line}`,
    detail: h.symbol ? h.preview.trim() : undefined,
    badge: h.kind ?? 'text',
    score: scoreContent(h, index, query),
    activate: { to: 'file', path: h.path, line: h.line, column: h.column }
  };
}

/**
 * One client per project for the life of the source, so its lanes supersede: each keystroke's
 * search aborts the one before it, upstream too. Replaced when the project changes.
 */
function clientCache() {
  let current: CodeIntelClient | null = null;
  return (target: CodeTarget): CodeIntelClient => {
    if (current && sameCodeTarget(current.target, target)) return current;
    current?.dispose();
    current = createCodeIntelClient(target);
    return current;
  };
}

export function createCodeSearchSource(clientFor = clientCache()): SearchSource {
  return {
    id: 'code',
    label: 'Code',
    owner: 'builtin',
    minQueryLength: 2,
    requiresProject: true,
    maxHits: 8,
    async search(ctx: SearchContext): Promise<SearchHit[]> {
      const project = ctx.project!;
      const target: CodeTarget = { sessionManagerId: project.sessionManagerId, root: project.root };
      const status = await codeIntelStore.ensureStatus(target);
      if (ctx.signal.aborted) return [];
      if (!status.available) {
        // One quiet, actionable row — the user learns why there are no code results.
        const msg = unavailableMessage(status, project.hostLabel);
        return [{ key: 'unavailable', title: msg.title, detail: msg.hint ?? undefined, badge: 'code', score: 0 }];
      }
      const ops = new Set(status.operations);
      const client = clientFor(target);
      const opts = { signal: ctx.signal };
      const [symbols, content] = await Promise.all([
        ops.size === 0 || ops.has('symbols')
          ? client.symbols({ query: ctx.query.trim(), max: SYMBOL_MAX }, opts)
          : Promise.resolve(null),
        (ops.size === 0 || ops.has('search')) && (status.searchModes.length === 0 || status.searchModes.includes('literal'))
          ? client.search(ctx.query.trim(), { mode: 'literal', max: CONTENT_MAX }, opts)
          : Promise.resolve(null)
      ]);
      const hits: SearchHit[] = [];
      if (symbols?.ok && symbols.value.available) {
        hits.push(...symbols.value.symbols.map((s) => symbolHit(project.root, s, ctx.query)));
      }
      if (content?.ok && content.value.available) {
        hits.push(...content.value.results.map((h, i) => contentHit(project.root, h, i, ctx.query)));
      }
      return hits;
    }
  };
}

/** The panel commands, matched by name: "code sum", "module", "map". */
export const CODE_COMMANDS: ReadonlyArray<{ kind: string; title: string; keywords: string; detail: string }> = [
  { kind: 'codeSummary', title: 'Code summary', keywords: 'code summary overview project languages entry points', detail: 'Languages, size, entry points and modules of this project' },
  { kind: 'codeModules', title: 'Module map', keywords: 'module map dependencies graph imports calls architecture', detail: 'Interactive module dependency graph of this project' },
  { kind: 'checks', title: 'Checks', keywords: 'checks build test lint errors warnings failed diagnostics status', detail: 'Build, test and lint results in this project' }
];

export function createCodeCommandSource(): SearchSource {
  return {
    id: 'code-commands',
    label: 'Project',
    owner: 'builtin',
    minQueryLength: 2,
    requiresProject: true,
    maxHits: 3,
    search(ctx: SearchContext): SearchHit[] {
      const root = ctx.project!.root;
      const name = relativeToProject('', root).split('/').filter(Boolean).pop() ?? root;
      return CODE_COMMANDS
        .filter((c) => matchesWords(`${c.title} ${c.keywords}`, ctx.query))
        .map((c) => ({
          key: c.kind,
          title: `${c.title}: ${name}`,
          detail: c.detail,
          badge: 'panel',
          // A command the user named outranks a fuzzy code hit for the same words.
          score: matchesWords(c.title, ctx.query) ? 0.95 : 0.7,
          activate: { to: 'panel', kind: c.kind, args: null }
        }));
    }
  };
}

let registered = false;

/** Register the built-ins once. Called by the overlay on mount; idempotent. */
export function ensureBuiltinSearchSources(): void {
  if (registered) return;
  registered = true;
  registerSearchSource(createCodeCommandSource());
  registerSearchSource(createCodeSearchSource());
  // Window commands ride the same registration: one place the overlay's built-ins come from.
  registerSearchSource(createFleetCommandSource());
}
