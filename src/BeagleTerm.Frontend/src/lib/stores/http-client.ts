/**
 * The HTTP client panel's wire: every call goes to the `http.*` capability on the HOST of the
 * session the panel is bound to (`sessionManagerId`), so a request from a WSL or SSH panel goes out
 * from that host and its collections and environments are that host's files.
 *
 * Nothing here decides anything about a request. What curl/wget arguments parse to (`bctl
 * http`, the panel's import), how a request is formatted back to curl, variable and secret
 * resolution, which credentials are blanked when a definition is persisted — all of that is the
 * daemon's (`HttpCommandLine`, `CurlFormatter`, `HttpVariables`, `HttpCredentials`). A curl the user
 * types is never this panel's: it runs the real program. This module mints the
 * calls (through `rpc.ts`, so correlation, silence deadlines and Abort all apply) and normalises
 * what comes back so a widget can never be handed a half-shaped object.
 */
import { tryRequest, RpcError, type RpcOutcome } from '$lib/stores/rpc';

export interface HttpKeyValue {
  name: string;
  value: string;
  enabled: boolean;
  /** A typed credential the daemon blanked when this was persisted; the user re-enters it. */
  redacted?: boolean;
}

export type HttpBodyMode = 'none' | 'raw' | 'json' | 'form' | 'multipart';
export type HttpAuthType = 'none' | 'bearer' | 'basic' | 'apiKey';

export interface HttpBodySpec {
  mode: HttpBodyMode;
  text?: string | null;
  contentType?: string | null;
  fields: HttpKeyValue[];
}

export interface HttpAuthSpec {
  type: HttpAuthType;
  token?: string | null;
  username?: string | null;
  password?: string | null;
  keyName?: string | null;
  keyValue?: string | null;
  keyIn?: 'header' | 'query' | null;
  /** A typed password, token or key value was blanked when persisted. */
  redacted?: boolean;
}

export interface HttpRequestSpec {
  method: string;
  url: string;
  query: HttpKeyValue[];
  headers: HttpKeyValue[];
  body: HttpBodySpec;
  auth: HttpAuthSpec;
  insecure: boolean;
  followRedirects: boolean;
  timeoutSeconds?: number | null;
  compressed: boolean;
  failOnError: boolean;
  /** What a persist blanked ("Authorization header", "Basic password", "URL password"): to re-enter. */
  redactedFields?: string[] | null;
}

export interface HttpResponseView {
  status: number;
  statusText?: string | null;
  elapsedMs: number;
  sizeBytes: number;
  contentType?: string | null;
  headers: HttpKeyValue[];
  body?: string | null;
  bodyTruncated: boolean;
  error?: string | null;
  insecure: boolean;
  credentialsWithheld: boolean;
}

export interface HttpHistoryEntry {
  id: number;
  at: string;
  method: string;
  url: string;
  status: number;
  elapsedMs: number;
  sizeBytes: number;
  error?: string | null;
  request?: HttpRequestSpec | null;
}

export interface HttpCollectionItem {
  id: string;
  name: string;
  folder: string;
  request: HttpRequestSpec;
}

export interface HttpCollection {
  name: string;
  items: HttpCollectionItem[];
}

export interface HttpEnvironment {
  name: string;
  variables: HttpKeyValue[];
}

/** What a panel holds: the editable request and the last response (absent until sent). */
export interface HttpPanelData {
  request: HttpRequestSpec;
  response?: HttpResponseView | null;
}

/** The widget kind of an HTTP request panel (`HttpCredentials.PanelWidgetKind` on the daemon). */
export const HTTP_WIDGET_KIND = 'httpRequest';

// --- normalisation -----------------------------------------------------------------------------

function str(v: unknown, fallback = ''): string {
  return typeof v === 'string' ? v : fallback;
}

function rows(v: unknown): HttpKeyValue[] {
  if (!Array.isArray(v)) return [];
  return v
    .filter((r): r is Record<string, unknown> => !!r && typeof r === 'object')
    .map((r) => ({ name: str(r.name), value: str(r.value), enabled: r.enabled !== false, ...(r.redacted === true ? { redacted: true } : {}) }));
}

const BODY_MODES: readonly HttpBodyMode[] = ['none', 'raw', 'json', 'form', 'multipart'];
const AUTH_TYPES: readonly HttpAuthType[] = ['none', 'bearer', 'basic', 'apiKey'];

export function emptyRequest(): HttpRequestSpec {
  return {
    method: 'GET',
    url: '',
    query: [],
    headers: [],
    body: { mode: 'none', text: null, contentType: null, fields: [] },
    auth: { type: 'none' },
    insecure: false,
    followRedirects: false,
    timeoutSeconds: null,
    compressed: false,
    failOnError: false
  };
}

/** A request read defensively from whatever a payload, a persisted panel or a reply carried. */
export function normalizeRequest(raw: unknown): HttpRequestSpec {
  if (!raw || typeof raw !== 'object') return emptyRequest();
  const r = raw as Record<string, unknown>;
  const body = (r.body && typeof r.body === 'object' ? r.body : {}) as Record<string, unknown>;
  const auth = (r.auth && typeof r.auth === 'object' ? r.auth : {}) as Record<string, unknown>;
  const mode = BODY_MODES.includes(body.mode as HttpBodyMode) ? (body.mode as HttpBodyMode) : 'none';
  const type = AUTH_TYPES.includes(auth.type as HttpAuthType) ? (auth.type as HttpAuthType) : 'none';
  const opt = (v: unknown) => (typeof v === 'string' ? v : null);
  return {
    method: str(r.method, 'GET') || 'GET',
    url: str(r.url),
    query: rows(r.query),
    headers: rows(r.headers),
    body: { mode, text: opt(body.text), contentType: opt(body.contentType), fields: rows(body.fields) },
    auth: {
      type,
      token: opt(auth.token),
      username: opt(auth.username),
      password: opt(auth.password),
      keyName: opt(auth.keyName),
      keyValue: opt(auth.keyValue),
      keyIn: auth.keyIn === 'query' ? 'query' : auth.keyIn === 'header' ? 'header' : null,
      ...(auth.redacted === true ? { redacted: true } : {})
    },
    insecure: r.insecure === true,
    followRedirects: r.followRedirects === true,
    timeoutSeconds: typeof r.timeoutSeconds === 'number' ? r.timeoutSeconds : null,
    compressed: r.compressed === true,
    failOnError: r.failOnError === true,
    ...(Array.isArray(r.redactedFields) && r.redactedFields.length > 0
      ? { redactedFields: r.redactedFields.filter((f): f is string => typeof f === 'string') }
      : {})
  };
}

/**
 * The request with the "re-enter these" markers dropped: once a request has been sent, what the user
 * supplied is what they meant. A later persist blanks typed credentials again on its own (daemon).
 */
export function withoutRedactionMarks(request: HttpRequestSpec): HttpRequestSpec {
  const unmark = (rows: HttpKeyValue[]): HttpKeyValue[] => rows.map((row) => ({ name: row.name, value: row.value, enabled: row.enabled }));
  const auth = { ...request.auth };
  delete auth.redacted;
  const next: HttpRequestSpec = {
    ...request, query: unmark(request.query), headers: unmark(request.headers), auth,
    body: { ...request.body, fields: unmark(request.body.fields) }
  };
  delete next.redactedFields;
  return next;
}

export function normalizeResponse(raw: unknown): HttpResponseView | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const num = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) ? v : 0);
  return {
    status: num(r.status),
    statusText: typeof r.statusText === 'string' ? r.statusText : null,
    elapsedMs: num(r.elapsedMs),
    sizeBytes: num(r.sizeBytes),
    contentType: typeof r.contentType === 'string' ? r.contentType : null,
    headers: rows(r.headers),
    body: typeof r.body === 'string' ? r.body : null,
    bodyTruncated: r.bodyTruncated === true,
    error: typeof r.error === 'string' ? r.error : null,
    insecure: r.insecure === true,
    credentialsWithheld: r.credentialsWithheld === true
  };
}

/** A widget payload (a panel's data, or a reply) as panel data. */
export function normalizePanelData(raw: Record<string, unknown> | null | undefined): HttpPanelData {
  return { request: normalizeRequest(raw?.request), response: normalizeResponse(raw?.response) };
}

// --- URL <-> query rows (display only: the daemon owns parsing a command line) ----------------

/** The URL as the user sees it: the request's URL with its enabled query rows. */
export function displayUrl(request: HttpRequestSpec): string {
  const q = request.query.filter((r) => r.enabled).map((r) => (r.value === '' ? r.name : `${r.name}=${r.value}`));
  return q.length ? `${request.url}?${q.join('&')}` : request.url;
}

/** Editing the URL box rewrites the enabled query rows; disabled rows are kept as they were. */
export function applyDisplayUrl(request: HttpRequestSpec, text: string): HttpRequestSpec {
  const at = text.indexOf('?');
  const url = at < 0 ? text : text.slice(0, at);
  const parsed: HttpKeyValue[] = at < 0 ? [] : text.slice(at + 1).split('&').filter(Boolean).map((part) => {
    const eq = part.indexOf('=');
    return eq < 0 ? { name: part, value: '', enabled: true } : { name: part.slice(0, eq), value: part.slice(eq + 1), enabled: true };
  });
  return { ...request, url, query: [...parsed, ...request.query.filter((r) => !r.enabled)] };
}

// --- calls -------------------------------------------------------------------------------------

export interface HttpCallOptions {
  signal?: AbortSignal;
  timeoutMs?: number;
}

function call0<T>(method: string, sessionManagerId: string, params: Record<string, unknown>, options: HttpCallOptions = {}): Promise<RpcOutcome<T>> {
  if (!sessionManagerId) {
    return Promise.resolve({ ok: false, error: new RpcError('backend', method, '', 'The panel has no session yet') });
  }
  // The binding goes LAST: params cannot re-point the call at another host.
  return tryRequest<T>(method, { ...params, sessionManagerId }, { signal: options.signal, timeoutMs: options.timeoutMs ?? 30_000 });
}

export interface HttpSendResult {
  request: HttpRequestSpec;
  response: HttpResponseView;
}

/** Send the request from the panel's host. Abort (the panel's Cancel) reaches the daemon's send. */
export function sendHttp(
  client: HttpPanelClient, request: HttpRequestSpec, environment: string | null, signal?: AbortSignal
): Promise<RpcOutcome<HttpSendResult>> {
  // A send may take as long as the request's own timeout; the silence deadline is what bounds it.
  return client.call<Record<string, unknown>>('http:send', environment ? { request, environment } : { request }, { signal, timeoutMs: 120_000 })
    .then((outcome) => outcome.ok
      ? {
          ok: true as const,
          value: {
            request: normalizeRequest(outcome.value.request ?? request),
            response: normalizeResponse(outcome.value.response) ?? normalizeResponse({ error: 'No response' })!
          }
        }
      : outcome);
}

export async function formatCurl(client: HttpPanelClient, request: HttpRequestSpec, includeCredentials: boolean): Promise<RpcOutcome<string>> {
  const outcome = await client.call<{ commandLine?: string }>('http:format', { request, includeCredentials });
  return outcome.ok ? { ok: true, value: str(outcome.value.commandLine) } : outcome;
}

export async function parseCurl(client: HttpPanelClient, commandLine: string): Promise<RpcOutcome<{ request: HttpRequestSpec | null; reason: string | null }>> {
  const outcome = await client.call<Record<string, unknown>>('http:parse', { commandLine });
  if (!outcome.ok) return outcome;
  return {
    ok: true,
    value: outcome.value.widget === true
      ? { request: normalizeRequest(outcome.value.request), reason: null }
      : { request: null, reason: str(outcome.value.reason, 'not a request the panel can take') }
  };
}

export async function listHistory(client: HttpPanelClient, limit = 50): Promise<RpcOutcome<HttpHistoryEntry[]>> {
  const outcome = await client.call<{ entries?: HttpHistoryEntry[] }>('http:history', { limit });
  return outcome.ok ? { ok: true, value: Array.isArray(outcome.value.entries) ? outcome.value.entries : [] } : outcome;
}

export async function historyEntry(client: HttpPanelClient, id: number): Promise<RpcOutcome<HttpRequestSpec | null>> {
  // The user is loading their own request back into their own editor: ask for it whole.
  const outcome = await client.call<{ entry?: HttpHistoryEntry }>('http:history', { id, includeCredentials: true });
  return outcome.ok ? { ok: true, value: outcome.value.entry?.request ? normalizeRequest(outcome.value.entry.request) : null } : outcome;
}

export interface Listed<T> { items: T[]; problem: string | null }

async function list<T>(client: HttpPanelClient, method: string): Promise<RpcOutcome<Listed<T>>> {
  const outcome = await client.call<{ items?: T[]; problem?: string }>(method, {});
  return outcome.ok
    ? { ok: true, value: { items: Array.isArray(outcome.value.items) ? outcome.value.items : [], problem: outcome.value.problem ?? null } }
    : outcome;
}

export const listCollections = (c: HttpPanelClient) => list<HttpCollection>(c, 'http:listCollections');
export const listEnvironments = (c: HttpPanelClient) => list<HttpEnvironment>(c, 'http:listEnvironments');
/** Puts one request into a collection; the host keeps the others, which this window may not have seen. */
export const saveRequest = (c: HttpPanelClient, collection: string, item: HttpCollection['items'][number]) =>
  c.call<{ saved: boolean; preserved?: string | null; redacted?: string[] | null }>('http:saveRequest', { collection, item });
export const saveEnvironment = (c: HttpPanelClient, environment: HttpEnvironment) => c.call<{ saved: boolean; preserved?: string }>('http:saveEnvironment', { environment });
export const deleteCollection = (c: HttpPanelClient, name: string) => c.call<{ deleted: boolean }>('http:deleteCollection', { name });
export const deleteEnvironment = (c: HttpPanelClient, name: string) => c.call<{ deleted: boolean }>('http:deleteEnvironment', { name });

// --- the panel kind's binding ------------------------------------------------------------------

/**
 * Restoring an HTTP panel re-reads only its DEFINITION, which the binding carries (`args.request`).
 * It never sends: re-sending a POST because a window reloaded would be a side effect nobody asked
 * for. So the panel kind's refill is this local pseudo-method, answered without touching the wire.
 */
export const HTTP_RESTORE_METHOD = 'http:restore';

/** The largest request definition a panel persists with its binding (the layout row holds it). */
export const MAX_PERSISTED_REQUEST_CHARS = 64 * 1024;

export function restoreArgs(data: Record<string, unknown>): { request: string } | null {
  const request = normalizePanelData(data).request;
  if (!request.url) return null;
  const json = JSON.stringify(request);
  return json.length > MAX_PERSISTED_REQUEST_CHARS ? null : { request: json };
}

export function restoredData(args: Record<string, unknown> | null | undefined): Record<string, unknown> {
  if (typeof args?.request !== 'string') return {};
  try {
    return { request: normalizeRequest(JSON.parse(args.request)) };
  } catch {
    return {};
  }
}

// --- the panel client --------------------------------------------------------------------------

/**
 * A response handed to a panel as it opens (`bctl http --send`), so it opens showing it. Keyed
 * by the panel's unique `repoPath` and taken once, by that panel's first restore call. A
 * reload has no seed, so a restored panel shows its request and no response: nothing is re-sent.
 */
const seeds = new Map<string, HttpResponseView>();

export function seedPanelResponse(repoPath: string, response: HttpResponseView | null | undefined): void {
  if (response) seeds.set(repoPath, response);
}

export interface HttpPanelTarget {
  sessionManagerId: string;
  repoPath: string;
}

export interface HttpPanelClient {
  readonly target: HttpPanelTarget;
  readonly connected: boolean;
  connect(): void;
  disconnect(): void;
  dispose(): void;
  call<TResult = Record<string, unknown>>(
    method: string, params?: Record<string, unknown>, options?: HttpCallOptions
  ): Promise<RpcOutcome<TResult>>;
}

export const HTTP_PANEL_DISCONNECTED = 'The panel is disconnected';

/**
 * The client an HTTP panel talks through. Every call is bound to
 * the panel's session; `http:restore` is answered here, from the binding, and never reaches the
 * wire. Disconnect or dispose aborts whatever is in flight, a running Send included.
 */
/** Fires when either does (`AbortSignal.any` without relying on it, as code-intel does). */
function eitherSignal(a: AbortSignal, b: AbortSignal): AbortSignal {
  const controller = new AbortController();
  const abort = () => controller.abort();
  for (const s of [a, b]) {
    if (s.aborted) { controller.abort(); break; }
    s.addEventListener('abort', abort, { once: true });
  }
  return controller.signal;
}

export function createHttpPanelClient(target: HttpPanelTarget): HttpPanelClient {
  let connected = true;
  let disposed = false;
  let lifetime = new AbortController();

  function call<TResult>(
    method: string, params: Record<string, unknown> = {}, options: HttpCallOptions = {}
  ): Promise<RpcOutcome<TResult>> {
    if (method === HTTP_RESTORE_METHOD) {
      const value = { ...restoredData({ request: params.request }), response: seeds.get(target.repoPath) ?? null };
      seeds.delete(target.repoPath);
      return Promise.resolve({ ok: true, value: value as TResult });
    }
    if (!connected || disposed) {
      return Promise.resolve({ ok: false, error: new RpcError('aborted', method, '', HTTP_PANEL_DISCONNECTED) });
    }
    const signal = options.signal ? eitherSignal(lifetime.signal, options.signal) : lifetime.signal;
    return call0<TResult>(method, target.sessionManagerId, params, { ...options, signal });
  }

  return {
    target,
    get connected() { return connected && !disposed; },
    connect() { if (!disposed) connected = true; },
    disconnect() {
      connected = false;
      lifetime.abort();
      lifetime = new AbortController();
    },
    dispose() {
      disposed = true;
      lifetime.abort();
    },
    call
  };
}
