/**
 * "Serve" in the file explorers (docs/features/serve.md). What a file or folder can be served with is the host's
 * answer (`serve:detect` → the daemon's `serve.detect`): the page never reads a config. This store caches that
 * answer per (session, path) briefly — a menu opened twice in a row asks once — and starts what the user chose:
 * a terminal on the same host, in that folder, on the current desktop beside the explorer.
 *
 * Once started, the host is asked to say when the terminal listens (`serve:waitListening`, the daemon's own
 * process-tree port reading). A static server's page then opens in a browser panel; a dev server is offered the
 * way any dev server that says it is ready is offered today: a "Server Ready" toast with Open.
 */
import { flushSync } from 'svelte';
import { tryRequest } from '$lib/stores/rpc';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { openPage } from '$lib/stores/browser-open';
import { planView } from '$lib/stores/plan-view.svelte';
import { locateProcess } from '$lib/stores/window-commands';

export interface ServeRunning {
  processId: string;
  name?: string | null;
  ports: number[];
}

/** One thing that can be started: a config's command, or the static server (which carries `port` and `url`). */
export interface ServeEntry {
  id: string;
  label: string;
  source?: string;
  /** Null for a static server the host does not have (`reason` says what to install). */
  command: string | null;
  args: string[];
  display: string;
  title: string;
  serveLike?: boolean;
  port?: number;
  url?: string;
  reason?: string | null;
  running?: ServeRunning | null;
}

export interface ServeDetection {
  path: string;
  directory: string;
  isDirectory: boolean;
  static: ServeEntry | null;
  commands: ServeEntry[];
  notes: string[];
}

export type ServeState =
  | { status: 'loading' }
  | { status: 'ready'; detection: ServeDetection; at: number }
  | { status: 'error'; error: string; at: number };

/** How long an answer is reused before a menu asks again (running state changes as terminals start and end). */
export const SERVE_FRESH_MS = 4_000;
/** How long a started entry is given to start listening. */
export const SERVE_LISTEN_WAIT_MS = 120_000;

function key(sessionManagerId: string, path: string): string {
  return `${sessionManagerId}\u0000${path}`;
}

/** Whether an answer offers anything at all: a static server (even one the host lacks) or a command. */
export function hasServeEntries(state: ServeState | undefined): boolean {
  return state?.status === 'ready' && (state.detection.static !== null || state.detection.commands.length > 0);
}

export interface ServeDeps {
  detect(sessionManagerId: string, path: string): Promise<{ ok: true; detection: ServeDetection } | { ok: false; error: string }>;
  now(): number;
}

const liveDeps: ServeDeps = {
  async detect(sessionManagerId, path) {
    const outcome = await tryRequest<ServeDetection>('serve:detect', { sessionManagerId, path });
    if (!outcome.ok) return { ok: false, error: outcome.error.message };
    const d = outcome.value;
    return {
      ok: true,
      detection: {
        path: d.path, directory: d.directory, isDirectory: !!d.isDirectory,
        static: d.static ?? null, commands: Array.isArray(d.commands) ? d.commands : [], notes: Array.isArray(d.notes) ? d.notes : []
      }
    };
  },
  now: () => Date.now()
};

export class ServeStore {
  #states = $state.raw<Map<string, ServeState>>(new Map());
  #inFlight = new Map<string, Promise<void>>();
  readonly #deps: ServeDeps;

  constructor(deps: ServeDeps = liveDeps) {
    this.#deps = deps;
  }

  get(sessionManagerId: string | null | undefined, path: string | null | undefined): ServeState | undefined {
    if (!sessionManagerId || !path) return undefined;
    return this.#states.get(key(sessionManagerId, path));
  }

  #set(k: string, state: ServeState): void {
    this.#states = new Map(this.#states).set(k, state);
  }

  /** Asks the host unless a fresh answer (younger than `maxAgeMs`) is held. Resolves when the answer is in. */
  ensure(sessionManagerId: string | null | undefined, path: string | null | undefined, maxAgeMs = SERVE_FRESH_MS): Promise<void> {
    if (!sessionManagerId || !path) return Promise.resolve();
    const k = key(sessionManagerId, path);
    const pending = this.#inFlight.get(k);
    if (pending) return pending;
    const held = this.#states.get(k);
    if (held && held.status !== 'loading' && this.#deps.now() - held.at < maxAgeMs) return Promise.resolve();
    if (!held) this.#set(k, { status: 'loading' });
    const run = this.#deps.detect(sessionManagerId, path).then((outcome) => {
      this.#inFlight.delete(k);
      this.#set(k, outcome.ok
        ? { status: 'ready', detection: outcome.detection, at: this.#deps.now() }
        : { status: 'error', error: outcome.error, at: this.#deps.now() });
      flushSync();
    });
    this.#inFlight.set(k, run);
    return run;
  }

  /** Forgets every answer for a path (after starting something there, so the next menu shows it running). */
  invalidate(sessionManagerId: string, path: string): void {
    const next = new Map(this.#states);
    next.delete(key(sessionManagerId, path));
    this.#states = next;
  }
}

export const serveStore = new ServeStore();

// ---- acting on an entry --------------------------------------------------------------------

/**
 * Where the started terminal goes: a desktop, and a process on it to open beside. Defaults: the active desktop, beside
 * the process in front of it. `beside: null` opens it in front instead.
 */
export interface ServePlace {
  desktopId?: string | null;
  beside?: string | null;
}

/** The page a running entry serves: the static server's page on its own port, else the first port it listens on. */
export function runningUrl(detection: ServeDetection, entry: ServeEntry): string | null {
  const port = entry.running?.ports[0];
  if (port === undefined) return null;
  if (entry.id === detection.static?.id) {
    const page = detection.isDirectory ? '' : encodeURIComponent(detection.path.split(/[\\/]/).pop() ?? '');
    return `http://127.0.0.1:${port}/${page}`;
  }
  return `http://localhost:${port}/`;
}

/** Brings the terminal running an entry forward: its desktop, in front. False when no desktop here shows it. */
export function goToServeTerminal(entry: ServeEntry): boolean {
  const id = entry.running?.processId;
  const at = id ? locateProcess(desktopStore.desktops, id) : undefined;
  if (!at) {
    notificationStore.showToast('Not on a desktop',
      `${entry.running?.name ?? entry.display} runs on the host, but no desktop in this window shows its terminal.`, 'info');
    return false;
  }
  planView.close();
  desktopStore.setActiveDesktop(at.desktopId);
  desktopStore.foregroundProcess(at.desktopId, at.processId);
  return true;
}

export function openServeInBrowser(sessionManagerId: string, detection: ServeDetection, entry: ServeEntry): void {
  const url = runningUrl(detection, entry);
  if (url) void openPage({ url, sessionManagerId, target: 'panel' });
}

/**
 * Starts an entry: a terminal on the session's host (its own session there, like any tile, so it restores and is
 * killable on its own), in the entry's folder, named for what it runs. Then waits for it to listen and offers the
 * page. Returns the new tile's process id, or null when nothing was started.
 */
export function startServe(sessionManagerId: string, detection: ServeDetection, entry: ServeEntry, place: ServePlace = {}): string | null {
  if (!entry.command) {
    if (entry.reason) notificationStore.showToast('Cannot serve', entry.reason, 'warning');
    return null;
  }
  const desktopId = place.desktopId ?? desktopStore.activeDesktopId;
  if (!desktopId) return null;
  const sm = sessionManagerStore.getSessionManager(sessionManagerId);
  const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
    ? { kind: sm.connectionKind, uri: sm.connectionUri }
    : undefined;
  const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
  const wanted = place.beside === undefined ? desktop?.foregroundProcessId : place.beside;
  const beside = wanted && desktop?.processes.some((p) => p.id === wanted) ? wanted : undefined;
  const tile = desktopStore.createPtyProcess(desktopId, entry.command, entry.args, undefined, {
    name: entry.title,
    byUser: true,
    // A server the user started here is meant to stay up: it may be run again after the session server went.
    rerun: true,
    cwd: detection.directory,
    ...(source ? { source } : {}),
    ...(beside ? { beside } : {})
  });
  serveStore.invalidate(sessionManagerId, detection.path);
  void offerWhenListening(sessionManagerId, detection, entry);
  return tile || null;
}

async function offerWhenListening(sessionManagerId: string, detection: ServeDetection, entry: ServeEntry): Promise<void> {
  const isStatic = entry.id === detection.static?.id;
  const outcome = await tryRequest<{ listening: boolean; ports: number[]; reason?: string }>('serve:waitListening', {
    sessionManagerId,
    path: detection.path,
    entryId: entry.id,
    ...(isStatic && entry.port ? { port: entry.port } : {}),
    timeoutMs: SERVE_LISTEN_WAIT_MS
  }, { timeoutMs: SERVE_LISTEN_WAIT_MS + 15_000 });
  if (!outcome.ok || !outcome.value.listening) return;
  const port = outcome.value.ports[0];
  if (isStatic && entry.url) {
    void openPage({ url: entry.url, sessionManagerId, target: 'panel' });
    return;
  }
  if (port === undefined) return;
  // The dev server may have said so itself ("Local: http://…", the built-in watch rule): one offer per port.
  const offered = notificationStore.toasts.some((t) => t.notification.payload?.$type === 'serverReady'
    && (t.notification.payload.port === port || t.notification.payload.url.includes(`:${port}`)));
  if (offered) return;
  const url = `http://localhost:${port}/`;
  notificationStore.showToast('Server Ready', `${entry.title} is listening on :${port}`, 'success', {
    payload: { $type: 'serverReady', url, port },
    origin: { sessionManagerId },
    dedupeKey: `serve:${sessionManagerId}:${port}`
  });
}
