import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
vi.mock('$lib/stores/rpc', async () => {
  const actual = await vi.importActual<typeof import('$lib/stores/rpc')>('$lib/stores/rpc');
  return { ...actual, tryRequest: (...args: unknown[]) => tryRequest(...args) };
});
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import {
  applyDisplayUrl, createHttpPanelClient, displayUrl, emptyRequest, HTTP_RESTORE_METHOD, normalizeRequest,
  restoreArgs, restoredData, seedPanelResponse, sendHttp, withoutRedactionMarks
} from './http-client';
import { panelKinds } from './widget-panel-kinds.svelte';

beforeEach(() => tryRequest.mockReset());

describe('http-client store', () => {
  it('a panel is named by its request, never by its id, and shows no credentials', () => {
    const target = { sessionManagerId: 'sm', repoPath: 'http:7797622b-66f1-4bc6-a65f-d0d8ba83635a' };
    const named = (method: string, url: string) =>
      panelKinds.subjectOf('httpRequest', target, restoreArgs({ request: { method, url } }));
    expect(named('GET', 'http://localhost:3000/api/items')).toBe('GET localhost:3000/api/items');
    expect(named('POST', 'https://me:pw@api.example/v1?token=abc#x')).toBe('POST api.example/v1');
    expect(named('GET', '{{base}}/items?key=abc')).toBe('GET {{base}}/items');
    expect(named('GET', 'me:pw@api.example/v1')).toBe('GET api.example/v1');
    expect(panelKinds.subjectOf('httpRequest', target, null)).toBe('request');
    expect(panelKinds.boundTo('httpRequest', target, null)).toBe('request');
    expect(panelKinds.subjectOf('gitStatus', { sessionManagerId: 'sm', repoPath: '/srv/api/' }, null)).toBe('api');
  });

  it('every call is bound to the panel session, and params cannot re-point it', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { response: { status: 204 } } });
    const client = createHttpPanelClient({ sessionManagerId: 'sm-wsl', repoPath: 'http:1' });
    const outcome = await sendHttp(client, { ...emptyRequest(), url: 'http://h/' }, 'dev');
    expect(outcome.ok && outcome.value.response.status).toBe(204);
    const [method, payload] = tryRequest.mock.calls[0] as [string, Record<string, unknown>];
    expect(method).toBe('http:send');
    expect(payload.sessionManagerId).toBe('sm-wsl');
    expect(payload.environment).toBe('dev');

    await client.call('http:format', { sessionManagerId: 'sm-other', request: {} });
    expect((tryRequest.mock.calls[1][1] as Record<string, unknown>).sessionManagerId).toBe('sm-wsl');
  });

  it('a restore answers from the binding and never touches the wire', async () => {
    const client = createHttpPanelClient({ sessionManagerId: 'sm', repoPath: 'http:r' });
    const args = restoreArgs({ request: { method: 'POST', url: 'http://h/x', body: { mode: 'json', text: '{}' } } })!;
    seedPanelResponse('http:r', { status: 200, elapsedMs: 1, sizeBytes: 2, headers: [], body: 'ok', bodyTruncated: false, insecure: false, credentialsWithheld: false });

    const first = await client.call<Record<string, unknown>>(HTTP_RESTORE_METHOD, { request: args.request });
    expect(first.ok && (first.value.request as { method: string }).method).toBe('POST');
    expect(first.ok && (first.value.response as { body: string }).body).toBe('ok');
    // The seed (bctl http --send) is taken once: a later restore (a reload) shows no response.
    const again = await client.call<Record<string, unknown>>(HTTP_RESTORE_METHOD, { request: args.request });
    expect(again.ok && again.value.response).toBeNull();
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('the httpRequest panel kind persists the definition and refills locally', () => {
    const args = panelKinds.argsOf('httpRequest', { request: { url: 'http://h/' }, response: { status: 200, body: 'secret-body' } });
    expect(args).not.toBeNull();
    expect(String(args!.request)).not.toContain('secret-body');
    const refill = panelKinds.refillRequest('httpRequest', args);
    expect(refill?.method).toBe(HTTP_RESTORE_METHOD);
    expect(panelKinds.isPersistable('httpRequest')).toBe(true);
    // No URL: nothing to persist.
    expect(panelKinds.argsOf('httpRequest', { request: { url: '' } })).toBeNull();
  });

  it('a disconnected panel sends nothing', async () => {
    const client = createHttpPanelClient({ sessionManagerId: 'sm', repoPath: 'http:d' });
    client.disconnect();
    const outcome = await client.call('http:send', { request: {} });
    expect(outcome.ok).toBe(false);
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('normalises whatever arrives into a whole request', () => {
    const r = normalizeRequest({ method: 'PUT', body: { mode: 'bogus' }, auth: { type: 'bearer', token: 't' }, headers: [{ name: 'A' }, 3] });
    expect(r.body.mode).toBe('none');
    expect(r.auth).toMatchObject({ type: 'bearer', token: 't' });
    expect(r.headers).toEqual([{ name: 'A', value: '', enabled: true }]);
    expect(restoredData({ request: '{not json' })).toEqual({});
  });

  it('keeps the daemon\'s redaction marks, and drops them on request', () => {
    const r = normalizeRequest({
      url: 'http://h/', headers: [{ name: 'Authorization', value: '', redacted: true }],
      auth: { type: 'basic', username: 'u', password: '', redacted: true }, redactedFields: ['Authorization header', 'Basic password', 3]
    });
    expect(r.headers[0]).toEqual({ name: 'Authorization', value: '', enabled: true, redacted: true });
    expect(r.auth.redacted).toBe(true);
    expect(r.redactedFields).toEqual(['Authorization header', 'Basic password']);
    const clean = withoutRedactionMarks(r);
    expect(clean.headers[0]).toEqual({ name: 'Authorization', value: '', enabled: true });
    expect(clean.auth.redacted).toBeUndefined();
    expect(clean.redactedFields).toBeUndefined();
    expect(normalizeRequest({ url: 'http://h/' }).redactedFields).toBeUndefined();
  });

  it('the URL box and the query rows are one value', () => {
    const r = applyDisplayUrl({ ...emptyRequest(), query: [{ name: 'off', value: '1', enabled: false }] }, 'http://h/p?a=1&flag');
    expect(r.url).toBe('http://h/p');
    expect(r.query).toEqual([{ name: 'a', value: '1', enabled: true }, { name: 'flag', value: '', enabled: true }, { name: 'off', value: '1', enabled: false }]);
    expect(displayUrl(r)).toBe('http://h/p?a=1&flag');
  });
});
