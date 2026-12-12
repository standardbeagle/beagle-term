/**
 * BeagleTerm's usage-statistics and feedback collector (Cloudflare Worker + D1).
 *
 *   POST   /v1/batch            one install's day of counts; validated against the shared schema
 *   POST   /v1/feedback         a feedback message the user wrote and reviewed
 *   DELETE /v1/install/<id>     every raw row of an install, and its share of the aggregates
 *   GET    /v1/aggregates       ?kind=installs|features|perf|errors&from=YYYY-MM-DD&to=YYYY-MM-DD (bearer ADMIN_TOKEN)
 *   GET    /v1/health           liveness and the schema version
 *
 * What it never does: read or store the client's address, user agent or any other header beyond
 * Content-Type, Content-Length and (for /v1/aggregates) Authorization; log a request; keep a raw row
 * past 90 days. Cloudflare's edge sees the address in transit; nothing here receives it.
 */
import { schema } from './schema';
import {
  AGGREGATE_KINDS,
  type AggregateKind,
  type Batch,
  deleteInstall,
  expire,
  putBatch,
  putFeedback,
  readAggregates,
  withinRate,
} from './store';

export interface Env {
  DB: D1Database;
  /** Bearer token for GET /v1/aggregates (wrangler secret put ADMIN_TOKEN). Unset: the endpoint is closed. */
  ADMIN_TOKEN?: string;
}

/** Requests per window. Generous for an honest client (one batch a day), tight for anything else. */
export const LIMITS = {
  batchPerInstallPerHour: 20,
  feedbackPerHour: 300,
  deletesPerHour: 600,
} as const;

/** A batch for a day outside this window is refused: the app queues at most 14 days. */
const DAY_WINDOW_PAST = 15;
const DAY_WINDOW_FUTURE = 1;
const MAX_AGGREGATE_DAYS = 92;
const INSTALL_ID = /^[0-9a-f]{32}$/;
const DAY = /^\d{4}-\d{2}-\d{2}$/;

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    try {
      return await route(request, env);
    } catch {
      // Never the exception's text: it can carry a value from the request.
      return json(500, { error: 'internal' });
    }
  },

  async scheduled(_controller: ScheduledController, env: Env, ctx: ExecutionContext): Promise<void> {
    ctx.waitUntil(expire(env.DB, nowSeconds()).then(() => undefined));
  },
} satisfies ExportedHandler<Env>;

async function route(request: Request, env: Env): Promise<Response> {
  const url = new URL(request.url);
  const path = url.pathname.replace(/\/+$/, '');
  const now = nowSeconds();

  if (path === '/v1/batch') return request.method === 'POST' ? postBatch(request, env, now) : notAllowed('POST');
  if (path === '/v1/feedback') return request.method === 'POST' ? postFeedback(request, env, now) : notAllowed('POST');
  if (path.startsWith('/v1/install/')) {
    return request.method === 'DELETE' ? deleteRoute(path.slice('/v1/install/'.length), env, now) : notAllowed('DELETE');
  }
  if (path === '/v1/aggregates') return request.method === 'GET' ? getAggregates(request, url, env) : notAllowed('GET');
  if (path === '/v1/health') return request.method === 'GET' ? json(200, { ok: true, schema: schema.version }) : notAllowed('GET');
  return json(404, { error: 'not-found' });
}

async function postBatch(request: Request, env: Env, now: number): Promise<Response> {
  const body = await readJson(request, schema.maxBatchBytes);
  if (!body.ok) return body.response;
  const problems = schema.validateBatch(body.value, body.bytes);
  if (problems.length > 0) return json(400, { error: 'invalid', problems });
  const batch = body.value as Batch;
  if (!dayInWindow(batch.day, now)) return json(400, { error: 'day-out-of-range' });
  if (!(await withinRate(env.DB, `batch:${batch.installId}`, LIMITS.batchPerInstallPerHour, 3600, now))) {
    return json(429, { error: 'rate-limited' }, { 'retry-after': '3600' });
  }
  await putBatch(env.DB, batch, now);
  return json(202, { ok: true });
}

async function postFeedback(request: Request, env: Env, now: number): Promise<Response> {
  const body = await readJson(request, schema.maxFeedbackBytes);
  if (!body.ok) return body.response;
  const problems = schema.validateFeedback(body.value, body.bytes);
  if (problems.length > 0) return json(400, { error: 'invalid', problems });
  if (!(await withinRate(env.DB, 'feedback', LIMITS.feedbackPerHour, 3600, now))) {
    return json(429, { error: 'rate-limited' }, { 'retry-after': '3600' });
  }
  await putFeedback(env.DB, (body.value as { kind: string }).kind, body.value, now);
  return json(202, { ok: true });
}

async function deleteRoute(id: string, env: Env, now: number): Promise<Response> {
  if (!INSTALL_ID.test(id)) return json(400, { error: 'invalid-install-id' });
  if (!(await withinRate(env.DB, 'delete', LIMITS.deletesPerHour, 3600, now))) {
    return json(429, { error: 'rate-limited' }, { 'retry-after': '3600' });
  }
  const deleted = await deleteInstall(env.DB, id);
  return json(200, { ok: true, deleted });
}

async function getAggregates(request: Request, url: URL, env: Env): Promise<Response> {
  if (!(await authorized(request, env))) return json(401, { error: 'unauthorized' }, { 'www-authenticate': 'Bearer' });
  const kind = url.searchParams.get('kind') ?? 'features';
  if (!Object.hasOwn(AGGREGATE_KINDS, kind)) return json(400, { error: 'unknown-kind', kinds: Object.keys(AGGREGATE_KINDS) });
  const to = url.searchParams.get('to') ?? isoDay(nowSeconds());
  const from = url.searchParams.get('from') ?? isoDay(nowSeconds() - 30 * 86400);
  if (!DAY.test(from) || !DAY.test(to) || from > to) return json(400, { error: 'invalid-range' });
  if ((Date.parse(to) - Date.parse(from)) / 86_400_000 > MAX_AGGREGATE_DAYS) return json(400, { error: 'range-too-long', maxDays: MAX_AGGREGATE_DAYS });
  const result = await readAggregates(env.DB, kind as AggregateKind, from, to);
  return json(200, { kind, from, to, ...result });
}

/** Bearer token check in constant time (both sides hashed first, so length leaks nothing either). */
async function authorized(request: Request, env: Env): Promise<boolean> {
  const expected = env.ADMIN_TOKEN;
  if (!expected || expected.length < 16) return false;
  const header = request.headers.get('authorization') ?? '';
  const given = header.startsWith('Bearer ') ? header.slice('Bearer '.length) : '';
  const [a, b] = await Promise.all([sha256(given), sha256(expected)]);
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a[i] ^ b[i];
  return diff === 0 && given.length > 0;
}

async function sha256(s: string): Promise<Uint8Array> {
  return new Uint8Array(await crypto.subtle.digest('SHA-256', new TextEncoder().encode(s)));
}

type Read = { ok: true; value: unknown; bytes: number } | { ok: false; response: Response };

/** Reads a JSON body of at most `max` bytes without ever holding more than `max` + one chunk. */
async function readJson(request: Request, max: number): Promise<Read> {
  const type = request.headers.get('content-type') ?? '';
  if (!/^application\/json\b/i.test(type)) return { ok: false, response: json(415, { error: 'content-type' }) };
  const declared = Number(request.headers.get('content-length') ?? 'NaN');
  if (Number.isFinite(declared) && declared > max) return { ok: false, response: json(413, { error: 'too-large', maxBytes: max }) };
  if (!request.body) return { ok: false, response: json(400, { error: 'empty' }) };

  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let bytes = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    bytes += value.byteLength;
    if (bytes > max) {
      await reader.cancel();
      return { ok: false, response: json(413, { error: 'too-large', maxBytes: max }) };
    }
    chunks.push(value);
  }
  const all = new Uint8Array(bytes);
  let at = 0;
  for (const c of chunks) { all.set(c, at); at += c.byteLength; }
  try {
    return { ok: true, value: JSON.parse(new TextDecoder('utf-8', { fatal: true, ignoreBOM: false }).decode(all)), bytes };
  } catch {
    return { ok: false, response: json(400, { error: 'not-json' }) };
  }
}

function dayInWindow(day: string, now: number): boolean {
  const t = Date.parse(`${day}T00:00:00Z`);
  if (!Number.isFinite(t) || isoDay(t / 1000) !== day) return false;   // 2026-02-31 parses; it is not a day
  const today = Date.parse(`${isoDay(now)}T00:00:00Z`);
  return t >= today - DAY_WINDOW_PAST * 86_400_000 && t <= today + DAY_WINDOW_FUTURE * 86_400_000;
}

function isoDay(seconds: number): string {
  return new Date(seconds * 1000).toISOString().slice(0, 10);
}

function nowSeconds(): number {
  return Math.floor(Date.now() / 1000);
}

function notAllowed(allow: string): Response {
  return json(405, { error: 'method-not-allowed' }, { allow });
}

function json(status: number, body: unknown, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store', ...headers },
  });
}
