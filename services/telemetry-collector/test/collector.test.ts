import { createExecutionContext, createScheduledController, env, waitOnExecutionContext } from 'cloudflare:test';
import { beforeEach, describe, expect, it } from 'vitest';
import worker, { LIMITS } from '../src/index';

const BASE = 'https://telemetry.test';
const ID_A = 'a'.repeat(32);
const ID_B = 'b'.repeat(32);
const today = () => new Date().toISOString().slice(0, 10);
const daysAgo = (n: number) => new Date(Date.now() - n * 86_400_000).toISOString().slice(0, 10);

const app = { version: '1.4.2', channel: 'stable', install: 'installer', os: 'windows', osVersion: 'windows-11', arch: 'x64' };
function batch(installId = ID_A, day = daysAgo(1), extra: Record<string, unknown> = {}) {
  return {
    schema: 1,
    installId,
    day,
    app,
    features: { 'app.start': '2-4', 'session.wsl': '1' },
    perf: { startup: { '1-2s': '1' } },
    errors: [{ process: 'gui', type: 'System.IO.IOException', frames: ['BeagleTerm.App.Run'], count: '5-9' }],
    ...extra,
  };
}

async function call(method: string, path: string, body?: unknown, headers: Record<string, string> = {}) {
  const init: RequestInit = { method, headers: { ...headers } };
  if (body !== undefined) {
    init.body = typeof body === 'string' ? body : JSON.stringify(body);
    (init.headers as Record<string, string>)['content-type'] ??= 'application/json';
  }
  const res = await worker.fetch(new Request(BASE + path, init), env);
  return { status: res.status, body: (await res.json()) as Record<string, any>, headers: res.headers };
}

const admin = { authorization: 'Bearer test-admin-token-0123456789' };
const count = async (table: string) =>
  (await env.DB.prepare(`SELECT COUNT(*) AS n FROM ${table}`).first<{ n: number }>())!.n;

beforeEach(async () => {
  for (const t of ['batches', 'feedback', 'agg_installs', 'agg_features', 'agg_perf', 'agg_errors', 'rate']) {
    await env.DB.prepare(`DELETE FROM ${t}`).run();
  }
});

describe('POST /v1/batch', () => {
  it('stores a valid batch and adds it to the aggregates', async () => {
    expect((await call('POST', '/v1/batch', batch())).status).toBe(202);
    expect(await count('batches')).toBe(1);
    const agg = await call('GET', `/v1/aggregates?kind=features&from=${daysAgo(3)}&to=${today()}`, undefined, admin);
    expect(agg.status).toBe(200);
    const start = agg.body.rows.find((r: any) => r.feature === 'app.start');
    expect(start).toMatchObject({ installs: 1, events_min: 2, count_range: '2-4', version: '1.4.2', os: 'windows' });
  });

  it('refuses a field the schema does not name, and stores nothing', async () => {
    const res = await call('POST', '/v1/batch', batch(ID_A, daysAgo(1), { hostname: 'alice-laptop' }));
    expect(res.status).toBe(400);
    expect(res.body.error).toBe('invalid');
    expect(JSON.stringify(res.body)).not.toContain('alice-laptop');
    expect(await count('batches')).toBe(0);
    expect(await count('agg_installs')).toBe(0);
  });

  it('refuses a feature name that is not on the list', async () => {
    const res = await call('POST', '/v1/batch', batch(ID_A, daysAgo(1), { features: { 'git push origin main': '1' } }));
    expect(res.status).toBe(400);
  });

  it('refuses a body over the size limit before reading it all', async () => {
    const res = await call('POST', '/v1/batch', 'x'.repeat(40_000));
    expect(res.status).toBe(413);
  });

  it('refuses anything that is not JSON', async () => {
    expect((await call('POST', '/v1/batch', 'not json')).status).toBe(400);
    expect((await call('POST', '/v1/batch', 'a=b', { 'content-type': 'application/x-www-form-urlencoded' })).status).toBe(415);
  });

  it('refuses a day outside the window the app can queue', async () => {
    expect((await call('POST', '/v1/batch', batch(ID_A, daysAgo(40)))).status).toBe(400);
    expect((await call('POST', '/v1/batch', batch(ID_A, '2099-01-01'))).status).toBe(400);
    expect((await call('POST', '/v1/batch', batch(ID_A, '2026-02-31'))).status).toBe(400);
  });

  it('a resend of the same day replaces it, never double counts', async () => {
    await call('POST', '/v1/batch', batch());
    await call('POST', '/v1/batch', batch(ID_A, daysAgo(1), { features: { 'app.start': '100+' } }));
    expect(await count('batches')).toBe(1);
    const agg = await call('GET', `/v1/aggregates?kind=features&from=${daysAgo(3)}&to=${today()}`, undefined, admin);
    expect(agg.body.rows).toEqual([expect.objectContaining({ feature: 'app.start', count_range: '100+', installs: 1, events_min: 100 })]);
    const installs = await call('GET', `/v1/aggregates?kind=installs&from=${daysAgo(3)}&to=${today()}`, undefined, admin);
    expect(installs.body.rows).toEqual([expect.objectContaining({ installs: 1 })]);
  });

  it('rate-limits one install', async () => {
    let last = 0;
    for (let i = 0; i <= LIMITS.batchPerInstallPerHour; i++) last = (await call('POST', '/v1/batch', batch())).status;
    expect(last).toBe(429);
    expect((await call('POST', '/v1/batch', batch(ID_B))).status).toBe(202);   // another install is unaffected
  });

  it('never stores the address or any header', async () => {
    await call('POST', '/v1/batch', batch(), { 'cf-connecting-ip': '203.0.113.7', 'x-forwarded-for': '203.0.113.7', 'user-agent': 'secret-agent' });
    const dump = JSON.stringify(
      await Promise.all(['batches', 'agg_installs', 'agg_features', 'agg_perf', 'agg_errors', 'rate'].map((t) => env.DB.prepare(`SELECT * FROM ${t}`).all())),
    );
    expect(dump).not.toContain('203.0.113.7');
    expect(dump).not.toContain('secret-agent');
  });
});

describe('DELETE /v1/install/<id>', () => {
  it('removes every row of the install and its share of the aggregates, leaving others', async () => {
    await call('POST', '/v1/batch', batch(ID_A, daysAgo(1)));
    await call('POST', '/v1/batch', batch(ID_A, daysAgo(2)));
    await call('POST', '/v1/batch', batch(ID_B, daysAgo(1)));
    const res = await call('DELETE', `/v1/install/${ID_A}`);
    expect(res).toMatchObject({ status: 200, body: { ok: true, deleted: 2 } });

    const left = await env.DB.prepare('SELECT install_id FROM batches').all<{ install_id: string }>();
    expect(left.results.map((r) => r.install_id)).toEqual([ID_B]);
    const rate = await env.DB.prepare('SELECT key FROM rate').all<{ key: string }>();
    expect(rate.results.map((r) => r.key)).not.toContain(`batch:${ID_A}`);
    const features = await call('GET', `/v1/aggregates?kind=features&from=${daysAgo(5)}&to=${today()}`, undefined, admin);
    for (const r of features.body.rows) expect(r.installs).toBe(1);
    expect(features.body.rows.every((r: any) => r.day === daysAgo(1))).toBe(true);
  });

  it('answers an unknown id as deleted (nothing to delete) and refuses a malformed one', async () => {
    expect(await call('DELETE', `/v1/install/${ID_B}`)).toMatchObject({ status: 200, body: { deleted: 0 } });
    expect((await call('DELETE', '/v1/install/alice@example.com')).status).toBe(400);
    expect((await call('DELETE', `/v1/install/${ID_A.toUpperCase()}`)).status).toBe(400);
  });
});

describe('POST /v1/feedback', () => {
  it('stores what the user wrote, with no install id', async () => {
    expect((await call('POST', '/v1/feedback', { schema: 1, kind: 'idea', text: 'Please add X.' })).status).toBe(202);
    expect(await count('feedback')).toBe(1);
    expect((await call('POST', '/v1/feedback', { schema: 1, kind: 'idea', text: 'x', installId: ID_A })).status).toBe(400);
  });
});

describe('GET /v1/aggregates', () => {
  it('is closed without the bearer token', async () => {
    expect((await call('GET', '/v1/aggregates')).status).toBe(401);
    expect((await call('GET', '/v1/aggregates', undefined, { authorization: 'Bearer wrong-token-0123456789' })).status).toBe(401);
    expect((await call('GET', '/v1/aggregates', undefined, { authorization: 'Bearer ' })).status).toBe(401);
  });

  it('bounds the range and the kind', async () => {
    expect((await call('GET', '/v1/aggregates?kind=batches', undefined, admin)).status).toBe(400);
    expect((await call('GET', '/v1/aggregates?from=2026-01-01&to=2026-12-31', undefined, admin)).status).toBe(400);
    expect((await call('GET', '/v1/aggregates?from=2026-12-02&to=2026-12-01', undefined, admin)).status).toBe(400);
  });

  it('never exposes raw rows or install ids', async () => {
    await call('POST', '/v1/batch', batch());
    for (const kind of ['installs', 'features', 'perf', 'errors']) {
      const res = await call('GET', `/v1/aggregates?kind=${kind}&from=${daysAgo(3)}&to=${today()}`, undefined, admin);
      expect(res.status).toBe(200);
      expect(res.body.rows.length).toBeGreaterThan(0);
      expect(JSON.stringify(res.body)).not.toContain(ID_A);
    }
  });
});

describe('expiry', () => {
  it('removes raw rows and feedback past 90 days and keeps the aggregates', async () => {
    await call('POST', '/v1/batch', batch());
    await call('POST', '/v1/feedback', { schema: 1, kind: 'bug', text: 'old' });
    const old = Math.floor(Date.now() / 1000) - 91 * 86400;
    await env.DB.prepare('UPDATE batches SET received_at = ?').bind(old).run();
    await env.DB.prepare('UPDATE feedback SET received_at = ?').bind(old).run();
    await call('POST', '/v1/batch', batch(ID_B));

    const ctx = createExecutionContext();
    await worker.scheduled(createScheduledController(), env, ctx);
    await waitOnExecutionContext(ctx);

    const left = await env.DB.prepare('SELECT install_id FROM batches').all<{ install_id: string }>();
    expect(left.results.map((r) => r.install_id)).toEqual([ID_B]);
    expect(await count('feedback')).toBe(0);
    const installs = await call('GET', `/v1/aggregates?kind=installs&from=${daysAgo(3)}&to=${today()}`, undefined, admin);
    expect(installs.body.rows[0].installs).toBe(2);
  });
});

describe('routing', () => {
  it('answers unknown paths and wrong methods without detail', async () => {
    expect((await call('GET', '/v1/batch')).status).toBe(405);
    expect((await call('GET', '/admin')).status).toBe(404);
    expect(await call('GET', '/v1/health')).toMatchObject({ status: 200, body: { ok: true, schema: 1 } });
  });
});
