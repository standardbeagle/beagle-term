/**
 * Code intelligence: search, symbols, outlines, summaries and module graphs for a code project,
 * answered by whatever provider the project's HOST has (lci first; the backend capability is
 * provider-agnostic, so nothing here names one).
 *
 * ## Bound like git, for the same reasons
 *
 * A {@link CodeIntelClient} is bound to (sessionManagerId, root) when it is created and never
 * re-targets — exactly as `GitClient` binds to (session, repo). `sessionManagerId` says WHICH HOST
 * (a project on buildhost2 is indexed on buildhost2), `root` says WHICH PROJECT, pinned. Widgets receive a
 * client; they never choose a session. Every request carries both, on every method.
 *
 * ## Unavailable is an answer, not an error
 *
 * `available: false` (no provider installed, project not indexed yet) arrives with `reason` and
 * `hint` and is rendered as a quiet empty state. Only a transport or backend failure is an error.
 * `reason` is a CODE from the backend's allowlist (`CodeIntelReasons`: noProvider, indexing, ...)
 * and `hint` is the human sentence; `code-panels.unavailableMessage` turns the pair into what is
 * shown.
 *
 * ## Paths
 *
 * Every path in an answer is relative to the answer's root, '/'-separated, and the root itself is
 * `"."` (lci's root module). {@link projectPath} turns one into a host path; {@link scopeOf} reads a
 * scope where `"."` means the whole project.
 *
 * ## Superseded work is aborted
 *
 * Each typed method runs in a LANE (search, symbols, …): a new request in a lane aborts the one
 * before it, which also sends `rpc:cancel` upstream (rpc.ts). Typing a query therefore never piles
 * up stale searches behind the one the user is now looking at.
 */
import { flushSync } from 'svelte';
import { tryRequest, RpcError, type RpcOutcome } from '$lib/stores/rpc';
import { resolveRepo } from '$lib/stores/git';
import { isAbsoluteHostPath } from '$lib/utils/host-path';

// --- Wire shapes (normalised) ------------------------------------------------------------------

export interface CodeTarget {
  sessionManagerId: string;
  root: string;
}

export function sameCodeTarget(a: CodeTarget, b: CodeTarget): boolean {
  return a.sessionManagerId === b.sessionManagerId && a.root === b.root;
}

export interface CodeProvider {
  id: string;
  displayName: string;
}

/** Shared by every reply: `available: false` carries why, and what the user can do about it. */
export interface CodeAvailability {
  available: boolean;
  reason?: string;
  hint?: string;
}

export interface CodeIndexProgress {
  phase: string;
  percent: number;
  filesScanned: number;
  filesTotal: number;
}

export interface CodeStatus extends CodeAvailability {
  provider?: CodeProvider;
  operations: string[];
  /** Search modes the provider implements; empty when it did not say (assume literal). */
  searchModes: string[];
  /** The index is built. Absent from an available reply reads as ready. */
  ready: boolean;
  indexing?: CodeIndexProgress;
}

export type CodeSearchMode = 'literal' | 'regex' | 'semantic';

export interface CodeSearchHit {
  path: string;
  line: number;
  column?: number;
  preview: string;
  symbol?: string;
  kind?: string;
  score?: number;
}

export interface CodeSymbol {
  name: string;
  kind: string;
  path: string;
  line: number;
  container?: string;
  signature?: string;
  children?: CodeSymbol[];
}

export interface CodeLocation {
  path: string;
  line: number;
  column?: number;
  preview?: string;
}

export interface CodeLanguage { name: string; files: number; loc: number }
/** `kind` is what made it an entry point when the provider says: `api` (exported) or `main` (a binary). */
export interface CodeEntryPoint { name: string; path: string; line: number; kind?: string }
export interface CodeModuleSummary {
  path: string;
  /** Last path segment; `(root)` for `"."`. */
  name: string;
  /** Dominant language; empty when none is known. */
  language: string;
  files: number;
  symbols: number;
  loc: number;
  summary: string;
}

export interface CodeSummary extends CodeAvailability {
  root: string;
  /** The sub-path the summary is scoped to, or null for the whole project. */
  path: string | null;
  files: number;
  symbols: number;
  loc: number;
  languages: CodeLanguage[];
  entryPoints: CodeEntryPoint[];
  modules: CodeModuleSummary[];
  text: string;
  /** How sure the provider is of `entryPoints`: annotated | framework | heuristic. */
  entryPointConfidence?: string;
  /** Modules before the provider's cap; more than `modules.length` when it cut the list. */
  moduleCount: number;
}

export type CodeEdgeKind = 'import' | 'call';

export interface CodeModuleNode {
  id: string;
  path: string;
  name: string;
  language: string;
  files: number;
  symbols: number;
  loc: number;
}

export interface CodeModuleEdge {
  from: string;
  to: string;
  kind: CodeEdgeKind;
  weight: number;
}

export interface CodeModuleGraph extends CodeAvailability {
  nodes: CodeModuleNode[];
  edges: CodeModuleEdge[];
}

// --- Normalisers: the reply is third-party output, read defensively -----------------------------

const obj = (v: unknown): Record<string, unknown> =>
  v && typeof v === 'object' && !Array.isArray(v) ? (v as Record<string, unknown>) : {};
const arr = (v: unknown): unknown[] => (Array.isArray(v) ? v : []);
const str = (v: unknown, d = ''): string => (typeof v === 'string' ? v : d);
const optStr = (v: unknown): string | undefined => (typeof v === 'string' && v ? v : undefined);
const num = (v: unknown, d = 0): number => (typeof v === 'number' && Number.isFinite(v) ? v : d);
const optNum = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

function availability(raw: Record<string, unknown>): CodeAvailability {
  // Absent means available: a provider that answered with results did not need to say so.
  const out: CodeAvailability = { available: raw.available !== false };
  const reason = optStr(raw.reason);
  const hint = optStr(raw.hint);
  if (reason) out.reason = reason;
  if (hint) out.hint = hint;
  return out;
}

const strings = (v: unknown): string[] => arr(v).filter((o): o is string => typeof o === 'string');

export function normalizeStatus(value: unknown): CodeStatus {
  const raw = obj(value);
  // The backend sends `provider` as the id with `providerDisplayName` beside it; a nested
  // {id, displayName} is accepted too.
  const nested = obj(raw.provider);
  const providerId = optStr(raw.provider) ?? optStr(nested.id);
  // A status with no explicit flag is NOT available: status is the one reply whose whole job
  // is to say so.
  const available = raw.available === true;
  const out: CodeStatus = {
    ...availability(raw),
    available,
    operations: strings(raw.operations),
    searchModes: strings(raw.searchModes),
    ready: available && raw.ready !== false
  };
  if (providerId) {
    out.provider = {
      id: providerId,
      displayName: optStr(raw.providerDisplayName) ?? optStr(nested.displayName) ?? providerId
    };
  }
  const ix = obj(raw.indexing);
  if (optStr(ix.phase)) {
    out.indexing = {
      phase: str(ix.phase), percent: num(ix.percent), filesScanned: num(ix.filesScanned), filesTotal: num(ix.filesTotal)
    };
  }
  return out;
}

function hit(v: unknown): CodeSearchHit | null {
  const r = obj(v);
  const path = str(r.path);
  if (!path) return null;
  // The backend's hit carries the matching line as `match` and the enclosing block as `context`.
  const context = obj(r.context);
  const out: CodeSearchHit = { path, line: Math.max(1, num(r.line, 1)), preview: str(r.match, str(r.preview)) };
  const column = optNum(r.column);
  const score = optNum(r.score);
  if (column !== undefined && column > 0) out.column = column;
  const sym = optStr(r.symbol) ?? optStr(context.blockName);
  const kind = optStr(r.kind) ?? optStr(context.blockType);
  if (sym) out.symbol = sym;
  if (kind) out.kind = kind;
  if (score !== undefined) out.score = score;
  return out;
}

function symbol(v: unknown, depth = 0): CodeSymbol | null {
  const r = obj(v);
  const name = str(r.name);
  if (!name) return null;
  const out: CodeSymbol = { name, kind: str(r.kind, 'symbol'), path: str(r.path), line: Math.max(1, num(r.line, 1)) };
  if (optStr(r.container)) out.container = str(r.container);
  if (optStr(r.signature)) out.signature = str(r.signature);
  // Bounded: an outline is a tree from a third party, and a cycle must not hang the page.
  if (depth < 16 && Array.isArray(r.children)) {
    out.children = r.children.map((c) => symbol(c, depth + 1)).filter((c): c is CodeSymbol => !!c);
  }
  return out;
}

function location(v: unknown): CodeLocation | null {
  const r = obj(v);
  const path = str(r.path);
  if (!path) return null;
  const out: CodeLocation = { path, line: Math.max(1, num(r.line, 1)) };
  const column = optNum(r.column);
  if (column !== undefined && column > 0) out.column = column;
  // A reference's line is its `context`; a definition is a symbol, whose `signature` is its line.
  const preview = optStr(r.preview) ?? optStr(r.context) ?? optStr(r.signature);
  if (preview) out.preview = preview;
  return out;
}

const nonNull = <T>(x: T | null): x is T => x !== null;

export function normalizeSearch(value: unknown): CodeAvailability & { results: CodeSearchHit[] } {
  const raw = obj(value);
  return { ...availability(raw), results: arr(raw.hits ?? raw.results).map(hit).filter(nonNull) };
}

export function normalizeSymbols(value: unknown): CodeAvailability & { symbols: CodeSymbol[] } {
  const raw = obj(value);
  return { ...availability(raw), symbols: arr(raw.symbols).map((s) => symbol(s)).filter(nonNull) };
}

export function normalizeLocations(value: unknown): CodeAvailability & { locations: CodeLocation[] } {
  const raw = obj(value);
  // `code:definition` answers `definitions`, `code:references` answers `references`.
  const list = raw.definitions ?? raw.references ?? raw.locations;
  return { ...availability(raw), locations: arr(list).map(location).filter(nonNull) };
}

export function normalizeSummary(value: unknown, root = '', path: string | null = null): CodeSummary {
  const raw = obj(value);
  return {
    ...availability(raw),
    root: str(raw.root, root),
    path: raw.path === undefined || raw.path === null ? scopeOf(path) : scopeOf(raw.path),
    files: num(raw.files),
    symbols: num(raw.symbols),
    loc: num(raw.loc),
    languages: arr(raw.languages).map((l) => {
      const r = obj(l);
      return { name: str(r.name, '?'), files: num(r.files), loc: num(r.loc) };
    }).filter((l) => l.name),
    entryPoints: arr(raw.entryPoints).map((e) => {
      const r = obj(e);
      const ep: CodeEntryPoint = { name: str(r.name), path: str(r.path), line: Math.max(1, num(r.line, 1)) };
      if (optStr(r.kind)) ep.kind = str(r.kind);
      return ep;
    }).filter((e) => e.path),
    // The root module's path is "" (lci's "." relativized): kept, never dropped.
    modules: arr(raw.modules).filter((m) => typeof obj(m).path === 'string').map((m) => {
      const r = obj(m);
      const p = str(r.path);
      return {
        path: p,
        name: optStr(r.name) ?? moduleName(p),
        language: str(r.language),
        files: num(r.files),
        symbols: num(r.symbols),
        loc: num(r.loc),
        summary: str(r.summary)
      };
    }),
    moduleCount: num(raw.moduleCount, arr(raw.modules).length),
    text: str(raw.text),
    ...(optStr(raw.entryPointConfidence) ? { entryPointConfidence: str(raw.entryPointConfidence) } : {})
  };
}

/** A module's display name from its path: the last segment, `(root)` for the project root. */
export function moduleName(path: string): string {
  if (!path || path === '.' || path === './') return '(root)';
  return path.split(/[\\/]/).filter(Boolean).pop() ?? path;
}

/** A scope as a summary or module request reads it: null for the whole project (`"."` or empty). */
export function scopeOf(path: unknown): string | null {
  if (typeof path !== 'string') return null;
  const p = path.trim();
  return p && p !== '.' && p !== './' && p !== '/' ? p : null;
}

/** A row that names a module: it has a string path (or id), even the root's empty one. */
function namesPath(row: unknown): boolean {
  const r = obj(row);
  return typeof r.path === 'string' || typeof r.id === 'string' || typeof r.id === 'number';
}

export function normalizeModules(value: unknown): CodeModuleGraph {
  const raw = obj(value);
  // The root module is id/path "" (lci's "." relativized): a row names a node when it carries
  // an id or a path at all, even an empty one.
  const nodes = arr(raw.nodes).filter(namesPath).map((n) => {
    const r = obj(n);
    const path = str(r.path);
    const id = typeof r.id === 'string' ? r.id : typeof r.id === 'number' ? String(r.id) : path;
    return {
      id,
      path,
      // The root module is id "." named "(root)".
      name: optStr(r.name) ?? moduleName(path || id),
      language: str(r.language),
      files: num(r.files),
      symbols: num(r.symbols),
      loc: num(r.loc)
    };
  });
  const ids = new Set(nodes.map((n) => n.id));
  const edges = arr(raw.edges).map((e) => {
    const r = obj(e);
    return {
      from: str(r.from),
      to: str(r.to),
      kind: (r.kind === 'call' ? 'call' : 'import') as CodeEdgeKind,
      weight: Math.max(1, num(r.weight, 1))
    };
    // An edge naming a node the reply did not list is dropped, never drawn to nowhere.
  }).filter((e) => ids.has(e.from) && ids.has(e.to) && e.from !== e.to);
  return { ...availability(raw), nodes, edges };
}

// --- Client --------------------------------------------------------------------------------------

/** Raised when a call is made on a disconnected client. Never reaches the wire. */
export const CODE_INTEL_DISCONNECTED = 'Code intelligence is disconnected for this panel.';

export interface CodeCallOptions {
  /** The caller's own lifetime (a component's, an overlay's). Aborting it settles the call. */
  signal?: AbortSignal;
  /**
   * The lane this call supersedes within. A typed method defaults to its own name (`search`,
   * `symbols`, …); pass `null` for a call that must not abort or be aborted by its siblings.
   */
  lane?: string | null;
  timeoutMs?: number;
}

export interface CodeIntelClient {
  readonly target: CodeTarget;
  readonly connected: boolean;
  connect(): void;
  disconnect(): void;
  dispose(): void;
  /** A raw `code:*` call carrying the binding. What a panel's refill and a plugin use. */
  call<TResult = Record<string, unknown>>(
    method: string,
    params?: Record<string, unknown>,
    options?: CodeCallOptions
  ): Promise<RpcOutcome<TResult>>;
  status(options?: CodeCallOptions): Promise<RpcOutcome<CodeStatus>>;
  search(
    query: string,
    params?: { mode?: CodeSearchMode; paths?: string[]; max?: number },
    options?: CodeCallOptions
  ): Promise<RpcOutcome<CodeAvailability & { results: CodeSearchHit[] }>>;
  symbols(
    params?: { query?: string; kind?: string; max?: number },
    options?: CodeCallOptions
  ): Promise<RpcOutcome<CodeAvailability & { symbols: CodeSymbol[] }>>;
  outline(path: string, options?: CodeCallOptions): Promise<RpcOutcome<CodeAvailability & { symbols: CodeSymbol[] }>>;
  definition(symbol: string, options?: CodeCallOptions): Promise<RpcOutcome<CodeAvailability & { locations: CodeLocation[] }>>;
  references(symbol: string, options?: CodeCallOptions): Promise<RpcOutcome<CodeAvailability & { locations: CodeLocation[] }>>;
  summary(params?: { path?: string | null }, options?: CodeCallOptions): Promise<RpcOutcome<CodeSummary>>;
  modules(
    params?: { depth?: number; path?: string | null; kinds?: CodeEdgeKind[] },
    options?: CodeCallOptions
  ): Promise<RpcOutcome<CodeModuleGraph>>;
}

/** An AbortSignal that fires when any of `signals` does. `AbortSignal.any` without relying on it. */
function anySignal(signals: (AbortSignal | undefined)[]): AbortSignal {
  const live = signals.filter((s): s is AbortSignal => !!s);
  const controller = new AbortController();
  const abort = () => controller.abort();
  for (const s of live) {
    if (s.aborted) { controller.abort(); break; }
    s.addEventListener('abort', abort, { once: true });
  }
  return controller.signal;
}

function mapOutcome<T, U>(outcome: RpcOutcome<T>, fn: (value: T) => U): RpcOutcome<U> {
  return outcome.ok ? { ok: true, value: fn(outcome.value) } : outcome;
}

export function createCodeIntelClient(target: CodeTarget): CodeIntelClient {
  let connected = true;
  let disposed = false;
  let lifetime = new AbortController();
  const lanes = new Map<string, AbortController>();

  function abortInFlight(): void {
    lifetime.abort();
    lifetime = new AbortController();
    lanes.clear();
  }

  function call<TResult = Record<string, unknown>>(
    method: string,
    params: Record<string, unknown> = {},
    options: CodeCallOptions = {}
  ): Promise<RpcOutcome<TResult>> {
    if (!connected || disposed) {
      return Promise.resolve<RpcOutcome<TResult>>({
        ok: false,
        error: new RpcError('aborted', method, '', CODE_INTEL_DISCONNECTED)
      });
    }
    let laneController: AbortController | undefined;
    const lane = options.lane;
    if (lane) {
      lanes.get(lane)?.abort();
      laneController = new AbortController();
      lanes.set(lane, laneController);
    }
    const signal = anySignal([lifetime.signal, options.signal, laneController?.signal]);
    const promise = tryRequest<TResult>(
      method,
      // The binding goes LAST: a caller's params cannot re-point the request at another project.
      { ...params, sessionManagerId: target.sessionManagerId, root: target.root },
      { signal, timeoutMs: options.timeoutMs }
    );
    if (lane && laneController) {
      void promise.then(() => {
        if (lanes.get(lane) === laneController) lanes.delete(lane);
      });
    }
    return promise;
  }

  const laneOf = (options: CodeCallOptions | undefined, name: string) =>
    ({ ...options, lane: options?.lane === undefined ? name : options.lane });

  return {
    target,
    get connected() { return connected && !disposed; },
    connect() { if (!disposed) connected = true; },
    disconnect() {
      if (!connected) return;
      connected = false;
      abortInFlight();
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      connected = false;
      abortInFlight();
    },
    call,
    async status(options) {
      return mapOutcome(await call('code:status', {}, laneOf(options, 'status')), normalizeStatus);
    },
    async search(query, params = {}, options) {
      const payload: Record<string, unknown> = { query };
      if (params.mode) payload.mode = params.mode;
      if (params.paths?.length) payload.paths = params.paths;
      if (params.max) payload.max = params.max;
      return mapOutcome(await call('code:search', payload, laneOf(options, 'search')), normalizeSearch);
    },
    async symbols(params = {}, options) {
      const payload: Record<string, unknown> = {};
      if (params.query) payload.query = params.query;
      if (params.kind) payload.kind = params.kind;
      if (params.max) payload.max = params.max;
      return mapOutcome(await call('code:symbols', payload, laneOf(options, 'symbols')), normalizeSymbols);
    },
    async outline(path, options) {
      return mapOutcome(await call('code:outline', { path }, laneOf(options, 'outline')), normalizeSymbols);
    },
    async definition(sym, options) {
      return mapOutcome(await call('code:definition', { symbol: sym }, laneOf(options, 'definition')), normalizeLocations);
    },
    async references(sym, options) {
      return mapOutcome(await call('code:references', { symbol: sym }, laneOf(options, 'references')), normalizeLocations);
    },
    async summary(params = {}, options) {
      const payload: Record<string, unknown> = {};
      const scope = scopeOf(params.path);
      if (scope) payload.path = scope;
      return mapOutcome(
        await call('code:summary', payload, laneOf(options, 'summary')),
        (v) => normalizeSummary(v, target.root, scope)
      );
    },
    async modules(params = {}, options) {
      const payload: Record<string, unknown> = {};
      if (params.depth) payload.depth = params.depth;
      const scope = scopeOf(params.path);
      if (scope) payload.path = scope;
      if (params.kinds?.length) payload.kinds = params.kinds;
      return mapOutcome(await call('code:modules', payload, laneOf(options, 'modules')), normalizeModules);
    }
  };
}

// --- Paths ---------------------------------------------------------------------------------------

/**
 * The host path of a project-relative path a provider returned. Providers may answer either way;
 * an absolute one is kept, a relative one is joined with the project root in the root's own
 * separator (a Windows root gets backslashes).
 */
export function projectPath(root: string, path: string): string {
  if (!path || path === '.' || path === './') return root;
  if (isAbsoluteHostPath(path)) return path;
  const sep = root.includes('\\') && !root.includes('/') ? '\\' : '/';
  const rel = path.replace(/^\.[\\/]/, '').replace(/[\\/]/g, sep);
  return root.replace(/[\\/]+$/, '') + sep + rel;
}

/** A provider path shown relative to its project, for row labels. */
export function relativeToProject(root: string, path: string): string {
  const norm = (p: string) => p.replace(/\\/g, '/').replace(/\/+$/, '');
  const r = norm(root);
  const p = norm(path);
  // The root itself (lci's "." module, or the root spelled out) is the empty relative path.
  if (p === '.' || p === '' || (r && p.toLowerCase() === r.toLowerCase())) return '';
  if (p.startsWith('./')) return p.slice(2);
  if (r && p.toLowerCase().startsWith(r.toLowerCase() + '/')) return p.slice(r.length + 1);
  return p;
}

// --- Store: what is known about each project, shared by every surface ----------------------------

const STATUS_TTL_MS = 60_000;
/** An index that is still building is asked again soon: it is about to change. */
const BUILDING_TTL_MS = 5_000;
const ttlOf = (s: CodeStatus) =>
  (s.reason === 'indexing' || (s.available && !s.ready) ? BUILDING_TTL_MS : STATUS_TTL_MS);
const PROJECT_TTL_MS = 30_000;

const keyOf = (t: CodeTarget) => `${t.sessionManagerId}\u0000${t.root}`;

interface StatusEntry { status: CodeStatus; at: number }

/**
 * Status per project and project-root per (session, cwd): asked once and shared, so opening the
 * go-to overlay ten times does not ask the host ten times whether a provider is installed.
 * Clients are NOT shared — each surface owns its client's lifetime.
 */
function createCodeIntelStore() {
  let statuses = $state.raw<Map<string, StatusEntry>>(new Map());
  const statusInFlight = new Map<string, Promise<CodeStatus>>();
  const projects = new Map<string, { root: string | null; at: number; promise?: Promise<string | null> }>();
  let now: () => number = () => Date.now();

  function statusFor(target: CodeTarget | null | undefined): CodeStatus | undefined {
    return target ? statuses.get(keyOf(target))?.status : undefined;
  }

  function put(key: string, status: CodeStatus): void {
    statuses = new Map(statuses).set(key, { status, at: now() });
    flushSync();
  }

  /**
   * The project's status, from cache when fresh. A failed request is reported as unavailable with
   * a reason — never thrown — and is NOT cached, so the next ask retries.
   */
  function ensureStatus(target: CodeTarget, opts: { force?: boolean } = {}): Promise<CodeStatus> {
    const key = keyOf(target);
    const cached = statuses.get(key);
    if (!opts.force && cached && now() - cached.at < ttlOf(cached.status)) return Promise.resolve(cached.status);
    const pending = statusInFlight.get(key);
    if (pending) return pending;
    const client = createCodeIntelClient(target);
    const promise = client.status({ lane: null }).then((outcome) => {
      statusInFlight.delete(key);
      client.dispose();
      if (outcome.ok) {
        put(key, outcome.value);
        return outcome.value;
      }
      return {
        available: false,
        reason: outcome.error.code === 'timeout' ? 'timeout' : 'providerUnavailable',
        operations: [],
        searchModes: [],
        ready: false
      } satisfies CodeStatus;
    });
    statusInFlight.set(key, promise);
    return promise;
  }

  /**
   * The code project a session's directory belongs to: the git working tree containing it, as the
   * HOST reports it (`resolveRepo`, the same reading the task store uses). Null outside a
   * repository. Cached briefly per (session, cwd); a `cd` is a different key.
   */
  function resolveProject(sessionManagerId: string, cwd: string): Promise<string | null> {
    const key = `${sessionManagerId}\u0000${cwd}`;
    const hit = projects.get(key);
    if (hit?.promise) return hit.promise;
    if (hit && now() - hit.at < PROJECT_TTL_MS) return Promise.resolve(hit.root);
    const promise = resolveRepo(sessionManagerId, cwd).then((loc) => {
      const root = loc?.root ?? null;
      projects.set(key, { root, at: now() });
      return root;
    });
    projects.set(key, { root: hit?.root ?? null, at: hit?.at ?? 0, promise });
    return promise;
  }

  /** A project root already known for (session, cwd), without asking. */
  function knownProject(sessionManagerId: string, cwd: string): string | null | undefined {
    const hit = projects.get(`${sessionManagerId}\u0000${cwd}`);
    return hit && !hit.promise ? hit.root : undefined;
  }

  function reset(): void {
    statuses = new Map();
    statusInFlight.clear();
    projects.clear();
    flushSync();
  }

  return {
    statusFor,
    ensureStatus,
    resolveProject,
    knownProject,
    reset,
    /** Tests only: a controllable clock for the TTLs. */
    setClockForTests(clock: (() => number) | null) { now = clock ?? (() => Date.now()); }
  };
}

export const codeIntelStore = createCodeIntelStore();
