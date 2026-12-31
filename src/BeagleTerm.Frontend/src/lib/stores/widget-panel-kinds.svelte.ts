/**
 * The kinds of widget panel there are, and what each needs: the client its binding gets, how it
 * re-derives its contents, and the component that renders it.
 *
 * This used to be a closed list in three places — `WidgetRenderer`'s session-bound loader map,
 * `widget-refill.ts`'s refillable set, and a hard-wired `createGitClient` in the panel store — so a
 * panel could only ever be a git panel. Code intelligence is the second family, and plugins may add
 * more; every one of them registers here, built-ins included, and the panel store, the renderer and
 * persistence all ask the registry instead of a list.
 *
 * A panel is still identified by (sessionManagerId, repoPath, kind). For a code panel `repoPath`
 * is the project root: the binding is the same shape, only the client that speaks over it differs.
 */
import type { Component } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import { loadWithRetry } from '$lib/utils/load-retry';
import type { OnPanelData } from '$lib/utils/read-order';
import { createGitClient, type GitTarget } from '$lib/stores/git';
import { createCodeIntelClient } from '$lib/stores/code-intel.svelte';
import { createHttpPanelClient, HTTP_RESTORE_METHOD, HTTP_WIDGET_KIND, requestSubject, restoreArgs } from '$lib/stores/http-client';
import {
  isRefillableKind, normalizeRefill, panelArgs as gitPanelArgs, pointHistory, refillRequest as gitRefillRequest,
  type PanelArgs, type RefillRequest
} from '$lib/stores/widget-refill';
import {
  codeModulesArgs, codeModulesRefill, codeSummaryArgs, codeSummaryRefill, normalizeCodeModulesData,
  normalizeCodeSummaryData
} from '$lib/components/widgets/code-panels';
import { checksRefill, createChecksClient, normalizeChecksData } from '$lib/components/widgets/checks-panel';

export type { PanelArgs, RefillRequest };

/** The binding a panel's client is made from. Same shape as `GitTarget`; for code, repoPath = root. */
export type PanelTarget = GitTarget;

/**
 * What a panel and its widget may do with their binding. `GitClient` and `CodeIntelClient` both
 * satisfy it; a widget that needs more casts to the client its own kind registered.
 */
export interface PanelClient {
  readonly connected: boolean;
  connect(): void;
  disconnect(): void;
  dispose(): void;
  call<TResult = Record<string, unknown>>(
    method: string,
    params?: Record<string, unknown>
  ): Promise<RpcOutcome<TResult>>;
}

/** Props every panel widget receives. `onOpen`/`onSpawn` are the panel's way out to the desktop. */
export interface PanelWidgetProps {
  data: Record<string, unknown>;
  client: PanelClient;
  connected?: boolean;
  onData?: OnPanelData;
  /** Open a file on the panel's host (relative paths are the widget's to resolve). */
  onOpen?: (path: string, line?: number) => void;
  /** Open another panel on the same binding: a module's summary from the module map. */
  onSpawn?: (kind: string, args: PanelArgs | null) => void;
}

// Loose on purpose: built-in widgets declare their own client type in their props.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type PanelWidgetComponent = Component<any>;

/** Short repo label for a panel title: the last path segment, or the whole path if there is none. */
export function repoLabel(repoPath: string): string {
  const trimmed = repoPath.replace(/[/\\]+$/, '');
  const idx = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  return idx >= 0 ? trimmed.slice(idx + 1) || trimmed : trimmed;
}

export interface PanelKindDef {
  kind: string;
  /** Short header label ("git status", "code summary"). */
  title: string;
  /** Who registered it: 'builtin' or a plugin's name. */
  owner: string;
  /** The client a panel of this kind talks through. */
  createClient(target: PanelTarget): PanelClient;
  /** The widget. Loaded lazily, at most once per kind. */
  load(): Promise<{ default: PanelWidgetComponent }>;
  /** The call that re-derives a panel's contents, or null when these args cannot. Absent: never. */
  refill?(args: PanelArgs | null): RefillRequest | null;
  /** A refill reply in the shape the widget reads. Default: unchanged. */
  normalize?(value: Record<string, unknown>, args: PanelArgs | null): Record<string, unknown>;
  /** The arguments a panel's data was made with. Default: none. */
  args?(data: Record<string, unknown>): PanelArgs | null;
  /** What its data says while the contents for new arguments are on their way. Default: nothing. */
  pointing?(args: PanelArgs | null): Record<string, unknown>;
  /** What a panel is about, for its title. Default: the repository's folder name. */
  subject?(args: PanelArgs | null): string;
}

const GIT_TITLES: Record<string, string> = {
  gitStatus: 'git status',
  gitDag: 'git graph',
  gitBlame: 'git blame',
  gitBisect: 'git bisect',
  gitConflict: 'git conflicts',
  gitHistory: 'rebase preview'
};

const GIT_LOADERS: Record<string, () => Promise<{ default: PanelWidgetComponent }>> = {
  gitStatus: () => import('$lib/components/widgets/GitStatusWidget.svelte'),
  gitDag: () => import('$lib/components/widgets/GitDagWidget.svelte'),
  gitBlame: () => import('$lib/components/widgets/GitBlameWidget.svelte'),
  gitBisect: () => import('$lib/components/widgets/GitBisectWidget.svelte'),
  gitConflict: () => import('$lib/components/widgets/GitConflictWidget.svelte'),
  gitHistory: () => import('$lib/components/widgets/GitHistoryWidget.svelte')
};

function gitKind(kind: string): PanelKindDef {
  return {
    kind,
    title: GIT_TITLES[kind] ?? kind,
    owner: 'builtin',
    createClient: (target) => createGitClient(target),
    load: GIT_LOADERS[kind],
    refill: isRefillableKind(kind) ? (args) => gitRefillRequest(kind, args) : undefined,
    normalize: (value, args) => normalizeRefill(kind, value, args),
    args: (data) => gitPanelArgs(kind, data),
    pointing: kind === 'gitHistory' ? pointHistory : undefined
  };
}

const codeClient = (target: PanelTarget): PanelClient =>
  createCodeIntelClient({ sessionManagerId: target.sessionManagerId, root: target.repoPath });

const BUILTINS: PanelKindDef[] = [
  ...Object.keys(GIT_LOADERS).map(gitKind),
  {
    kind: 'codeSummary',
    title: 'code summary',
    owner: 'builtin',
    createClient: codeClient,
    load: () => import('$lib/components/widgets/CodeSummaryWidget.svelte'),
    refill: codeSummaryRefill,
    normalize: normalizeCodeSummaryData,
    args: codeSummaryArgs
  },
  {
    // The HTTP client. Its binding persists the request DEFINITION (`args.request`) and the refill
    // is a local pseudo-method the client answers from it: a restore never re-sends a request.
    kind: HTTP_WIDGET_KIND,
    title: 'http',
    owner: 'builtin',
    createClient: (target) => createHttpPanelClient(target),
    load: () => import('$lib/components/widgets/HttpRequestWidget.svelte'),
    refill: (args) => (typeof args?.request === 'string' ? { method: HTTP_RESTORE_METHOD, params: { request: args.request } } : null),
    args: (data) => restoreArgs(data),
    subject: requestSubject
  },
  {
    kind: 'codeModules',
    title: 'module map',
    owner: 'builtin',
    createClient: codeClient,
    load: () => import('$lib/components/widgets/ModuleMapWidget.svelte'),
    refill: codeModulesRefill,
    normalize: normalizeCodeModulesData,
    args: codeModulesArgs
  },
  {
    kind: 'checks',
    title: 'checks',
    owner: 'builtin',
    createClient: createChecksClient,
    load: () => import('$lib/components/widgets/ChecksWidget.svelte'),
    refill: checksRefill,
    normalize: (value) => normalizeChecksData(value)
  }
];

function createPanelKindRegistry() {
  let defs = $state.raw<Map<string, PanelKindDef>>(new Map(BUILTINS.map((d) => [d.kind, d])));
  const components = new Map<string, Promise<PanelWidgetComponent>>();

  /**
   * Register a kind. A built-in cannot be replaced — a plugin naming `gitStatus` would otherwise
   * take over every git panel — and the returned function unregisters exactly this definition.
   */
  function register(def: PanelKindDef): () => void {
    const existing = defs.get(def.kind);
    if (existing && existing.owner === 'builtin') {
      throw new Error(`Panel kind "${def.kind}" is built in and cannot be replaced.`);
    }
    defs = new Map(defs).set(def.kind, def);
    components.delete(def.kind);
    return () => {
      if (defs.get(def.kind) !== def) return;
      const next = new Map(defs);
      next.delete(def.kind);
      defs = next;
      components.delete(def.kind);
    };
  }

  function get(kind: string): PanelKindDef | undefined {
    return defs.get(kind);
  }

  function has(kind: string): boolean {
    return defs.has(kind);
  }

  /** The client for a panel. An unregistered kind gets a git client: the historical default. */
  function createClient(kind: string, target: PanelTarget): PanelClient {
    return (defs.get(kind)?.createClient ?? createGitClient)(target);
  }

  function refillRequest(kind: string, args: PanelArgs | null | undefined): RefillRequest | null {
    return defs.get(kind)?.refill?.(args ?? null) ?? null;
  }

  /** Whether a kind can ever survive a restart (a given panel may still lack its arguments). */
  function isPersistable(kind: string): boolean {
    return !!defs.get(kind)?.refill;
  }

  function normalize(kind: string, value: Record<string, unknown>, args: PanelArgs | null): Record<string, unknown> {
    const def = defs.get(kind);
    return def?.normalize ? def.normalize(value, args) : value;
  }

  function argsOf(kind: string, data: Record<string, unknown>): PanelArgs | null {
    return defs.get(kind)?.args?.(data) ?? null;
  }

  function pointing(kind: string, args: PanelArgs | null): Record<string, unknown> | null {
    return defs.get(kind)?.pointing?.(args) ?? null;
  }

  function loadComponent(kind: string): Promise<PanelWidgetComponent> | null {
    const cached = components.get(kind);
    if (cached) return cached;
    const def = defs.get(kind);
    if (!def) return null;
    const promise = loadWithRetry(() => def.load()).then((m) => m.default);
    components.set(kind, promise);
    // Forgotten, so the next panel of this kind asks again.
    promise.catch(() => components.delete(kind));
    return promise;
  }

  /** What a panel is about: the second half of its title. */
  function subjectOf(kind: string, target: PanelTarget, args: PanelArgs | null): string {
    return defs.get(kind)?.subject?.(args) ?? repoLabel(target.repoPath);
  }

  /** The same in full, for the tooltip: a repository's whole path. */
  function boundTo(kind: string, target: PanelTarget, args: PanelArgs | null): string {
    return defs.get(kind)?.subject?.(args) ?? target.repoPath;
  }

  function titleOf(kind: string): string {
    return defs.get(kind)?.title ?? kind;
  }

  return {
    get kinds(): readonly PanelKindDef[] { return [...defs.values()]; },
    register,
    get,
    has,
    createClient,
    refillRequest,
    isPersistable,
    normalize,
    argsOf,
    pointing,
    loadComponent,
    subjectOf,
    boundTo,
    titleOf
  };
}

export const panelKinds = createPanelKindRegistry();
