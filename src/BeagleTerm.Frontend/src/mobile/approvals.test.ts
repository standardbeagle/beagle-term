import { describe, it, expect, vi } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { b64url, createApprovals, fromB64url, type ApprovalsEnv } from './approvals';
import { buildMobileInbox, consentKey, parseConsent, rowKeyForRef, type ConsentCard } from './inbox-model';
import { createMobileInbox } from './mobile-inbox.svelte';

/**
 * The phone's consent approvals (DESIGN.md "Approvals"), with `navigator.credentials` and the web host mocked: Face ID
 * is asked once per answer, for exactly the challenge the host bound to that card and decision, and what goes back is
 * the authenticator's own bytes, base64url. A refusal is said in words; a remote host's card is never answered here.
 */

const enc = (s: string) => new TextEncoder().encode(s);
const buf = (u8: Uint8Array) => u8.buffer.slice(u8.byteOffset, u8.byteOffset + u8.byteLength) as ArrayBuffer;

interface Call {
  url: string;
  body: Record<string, unknown> | undefined;
  method: string;
}

/** A web host answering by path, recording what was posted. */
function fakeHost(routes: Record<string, (body: Record<string, unknown> | undefined) => { status?: number; body: unknown }>) {
  const calls: Call[] = [];
  const fetchFn = vi.fn(async (url: string, init?: RequestInit) => {
    const body = init?.body ? (JSON.parse(String(init.body)) as Record<string, unknown>) : undefined;
    calls.push({ url, body, method: init?.method ?? 'GET' });
    const r = routes[url]?.(body) ?? { status: 404, body: { error: 'not-found' } };
    const status = r.status ?? 200;
    return { ok: status >= 200 && status < 300, status, json: async () => r.body } as Response;
  });
  return { fetchFn, calls };
}

const CHALLENGE = b64url(enc('consent-challenge-bytes-0123456789abcdef'));
const CRED_ID = b64url(new Uint8Array([1, 2, 3, 4, 5]));

function fakeAuthenticator() {
  const assertion = {
    rawId: buf(new Uint8Array([1, 2, 3, 4, 5])),
    response: {
      clientDataJSON: buf(enc('{"type":"webauthn.get"}')),
      authenticatorData: buf(new Uint8Array([9, 9, 9])),
      signature: buf(new Uint8Array([7, 7]))
    }
  };
  const attestation = {
    rawId: buf(new Uint8Array([1, 2, 3, 4, 5])),
    response: { clientDataJSON: buf(enc('{"type":"webauthn.create"}')), attestationObject: buf(new Uint8Array([0xa3, 1, 2])) }
  };
  return {
    get: vi.fn(async (_o?: CredentialRequestOptions) => assertion as unknown as Credential),
    create: vi.fn(async (_o?: CredentialCreationOptions) => attestation as unknown as Credential)
  };
}

function env(host: ReturnType<typeof fakeHost>, credentials: ReturnType<typeof fakeAuthenticator> | null, platform = true): ApprovalsEnv {
  return { fetch: host.fetchFn, credentials, platformAuthenticator: async () => platform };
}

const challengeRoute = () => ({
  body: { challenge: CHALLENGE, rpId: 'box.tailnet.ts.net', allowCredentials: [{ type: 'public-key', id: CRED_ID }], userVerification: 'required', timeout: 60000 }
});

const card = (over: Partial<ConsentCard> = {}): ConsentCard => ({
  id: 'beagle-consent-3',
  ownerProcessId: 'p-build',
  title: 'Allow another client to kill this terminal?',
  markdown: '**claude** wants to **kill** this terminal',
  hostKey: 'local',
  via: null,
  since: 1000,
  ...over
});

describe('consent approvals (WebAuthn)', () => {
  it('answers with a fresh assertion bound to the card and decision, and posts the authenticator’s bytes', async () => {
    const host = fakeHost({
      '/api/consent/challenge': challengeRoute,
      '/api/consent/answer': () => ({ body: { delivered: true, decision: 'allow' } })
    });
    const auth = fakeAuthenticator();
    const approvals = createApprovals(env(host, auth));

    expect(await approvals.answer(card(), true)).toBeNull();

    expect(host.calls.map((c) => c.url)).toEqual(['/api/consent/challenge', '/api/consent/answer']);
    expect(host.calls[0].body).toEqual({ ownerProcessId: 'p-build', id: 'beagle-consent-3', decision: 'allow' });
    expect(auth.get).toHaveBeenCalledTimes(1);
    const pk = auth.get.mock.calls[0][0]!.publicKey!;
    expect(pk.userVerification).toBe('required');
    expect(pk.rpId).toBe('box.tailnet.ts.net');
    expect(b64url(pk.challenge as Uint8Array)).toBe(CHALLENGE);
    expect(b64url((pk.allowCredentials![0].id as Uint8Array))).toBe(CRED_ID);
    expect(host.calls[1].body).toEqual({
      ownerProcessId: 'p-build',
      id: 'beagle-consent-3',
      decision: 'allow',
      credentialId: CRED_ID,
      clientDataJSON: b64url(enc('{"type":"webauthn.get"}')),
      authenticatorData: b64url(new Uint8Array([9, 9, 9])),
      signature: b64url(new Uint8Array([7, 7]))
    });

    // Deny is a decision of its own: its own challenge, its own Face ID.
    expect(await approvals.answer(card(), false)).toBeNull();
    expect(host.calls[2].body).toMatchObject({ decision: 'deny' });
    expect(auth.get).toHaveBeenCalledTimes(2);
  });

  it('never answers a remote host’s card, and asks for no Face ID for it', async () => {
    const host = fakeHost({});
    const auth = fakeAuthenticator();
    const words = await createApprovals(env(host, auth)).answer(card({ via: 'host:me@box:22', hostKey: 'me@box:22' }), true);
    expect(words).toMatch(/that computer/);
    expect(host.calls).toEqual([]);
    expect(auth.get).not.toHaveBeenCalled();
  });

  it('says the host’s refusal in words, and asks for no Face ID when the scope is off', async () => {
    const host = fakeHost({ '/api/consent/challenge': () => ({ status: 403, body: { error: 'forbidden' } }) });
    const auth = fakeAuthenticator();
    const words = await createApprovals(env(host, auth)).answer(card(), true);
    expect(words).toMatch(/Settings › Remote access/);
    expect(auth.get).not.toHaveBeenCalled();
  });

  it('turns agent chats on with a fresh assertion bound to that scope', async () => {
    const host = fakeHost({
      '/api/scope/challenge': challengeRoute,
      '/api/scope/grant': () => ({ body: { granted: true, scope: 'chats' } })
    });
    const auth = fakeAuthenticator();
    expect(await createApprovals(env(host, auth)).turnOn('chats')).toBeNull();
    expect(host.calls.map((c) => c.url)).toEqual(['/api/scope/challenge', '/api/scope/grant']);
    expect(host.calls[0].body).toEqual({ scope: 'chats' });
    expect(auth.get).toHaveBeenCalledTimes(1);
    expect(host.calls[1].body).toMatchObject({ scope: 'chats', credentialId: CRED_ID, signature: b64url(new Uint8Array([7, 7])) });
  });

  it('a cancelled Face ID sheet sends nothing', async () => {
    const host = fakeHost({ '/api/consent/challenge': challengeRoute });
    const auth = fakeAuthenticator();
    auth.get.mockRejectedValueOnce(Object.assign(new Error('cancelled'), { name: 'NotAllowedError' }));
    expect(await createApprovals(env(host, auth)).answer(card(), true)).toBe('Cancelled.');
    expect(host.calls.map((c) => c.url)).toEqual(['/api/consent/challenge']);
  });

  it('an assertion the host refuses (no user verification, expired) comes back as words', async () => {
    for (const [error, pattern] of [
      ['no-user-verification', /not only a tap/],
      ['expired', /too long/],
      ['gone', /no longer open/]
    ] as const) {
      const host = fakeHost({
        '/api/consent/challenge': challengeRoute,
        '/api/consent/answer': () => ({ status: error === 'gone' ? 410 : 401, body: { error } })
      });
      expect(await createApprovals(env(host, fakeAuthenticator())).answer(card(), true)).toMatch(pattern);
    }
  });

  it('registers a platform credential with user verification required, from the host’s options', async () => {
    const host = fakeHost({
      '/api/webauthn/register/options': () => ({
        body: {
          challenge: CHALLENGE,
          rp: { id: 'box.tailnet.ts.net', name: 'BeagleTerm' },
          user: { id: b64url(new Uint8Array([5, 6, 7])), name: 'iPhone', displayName: 'iPhone' },
          pubKeyCredParams: [{ type: 'public-key', alg: -7 }, { type: 'public-key', alg: -257 }],
          timeout: 120000,
          attestation: 'none',
          authenticatorSelection: { authenticatorAttachment: 'platform', userVerification: 'required', residentKey: 'discouraged' }
        }
      }),
      '/api/webauthn/register': () => ({ body: { registered: true, approve: true } })
    });
    const auth = fakeAuthenticator();
    expect(await createApprovals(env(host, auth)).register()).toBeNull();
    const pk = auth.create.mock.calls[0][0]!.publicKey!;
    expect(pk.authenticatorSelection).toMatchObject({ authenticatorAttachment: 'platform', userVerification: 'required' });
    expect(pk.attestation).toBe('none');
    expect(Array.from(pk.user.id as Uint8Array)).toEqual([5, 6, 7]);
    expect(b64url(pk.challenge as Uint8Array)).toBe(CHALLENGE);
    expect(host.calls[1].body).toEqual({
      clientDataJSON: b64url(enc('{"type":"webauthn.create"}')),
      attestationObject: b64url(new Uint8Array([0xa3, 1, 2]))
    });
  });

  it('reports where the device stands', async () => {
    const status = (body: unknown, platform = true, creds: ReturnType<typeof fakeAuthenticator> | null = fakeAuthenticator()) =>
      createApprovals(env(fakeHost({ '/api/webauthn': () => ({ body }) }), creds, platform)).status();
    expect((await status({ registered: true, approve: true })).state).toBe('ready');
    expect((await status({ registered: false, approve: true })).state).toBe('unregistered');
    expect((await status({ registered: true, approve: false })).state).toBe('not-allowed');
    expect((await status({ registered: true, approve: true }, false)).state).toBe('unsupported');
    expect((await status({ registered: true, approve: true }, true, null)).state).toBe('unsupported');
  });

  it('base64url round-trips', () => {
    const bytes = new Uint8Array([0, 255, 250, 1, 62, 63]);
    expect(Array.from(fromB64url(b64url(bytes)))).toEqual(Array.from(bytes));
    expect(b64url(bytes)).not.toMatch(/[+/=]/);
  });
});

describe('consent cards in the inbox', () => {
  const surface = (over: Record<string, unknown> = {}) => ({
    id: 'beagle-consent-3',
    ownerProcessId: 'p-build',
    carrier: 'daemon',
    kind: 'markdown',
    title: 'Allow another client to kill this terminal?',
    data: { markdown: '**claude** wants to **kill** this terminal' },
    state: 'fresh',
    ...over
  });

  it('only a session-server consent question is a consent card', () => {
    expect(parseConsent(surface(), 5)?.id).toBe('beagle-consent-3');
    expect(parseConsent(surface({ carrier: 'rpc' }), 5)).toBeNull();
    expect(parseConsent(surface({ id: 'beagle-overuse-1' }), 5)).toBeNull();
    expect(parseConsent(surface({ id: 'beagle-consent-x' }), 5)).toBeNull();
    expect(parseConsent(surface({ state: 'closed' }), 5)).toBeNull();
  });

  it('is listed under Needs you, standing for its terminal (one fact, one row)', () => {
    const c = card();
    const inbox = buildMobileInbox({
      posts: [],
      consents: [c],
      activity: [
        { processId: 'p-build', sessionManagerId: null, hostKey: 'local', via: null, state: 'needs-input', background: false,
          evidence: null, title: null, agent: null, lastOutputAt: null, outcome: null, since: 10, project: null }
      ],
      hosts: [],
      now: 2000
    });
    expect(inbox.needs.map((r) => r.key)).toEqual([consentKey(c)]);
    expect(rowKeyForRef('term:p-build', inbox)).toBe(consentKey(c));
  });

  function transport(handlers: Record<string, () => RpcOutcome<unknown>>) {
    const subs = new Map<string, Set<(p: unknown) => void>>();
    const t: MobileTransport = {
      name: 'paired',
      start: async () => ({ kind: 'ready' }),
      saveFile: async () => ({ name: '', size: 0 }),
      scopes: async () => ['observe', 'respond', 'approve'],
      request: async <T,>(method: string) =>
        (handlers[method]?.() ?? { ok: false, error: new RpcError('backend', method, 'c', 'none') }) as RpcOutcome<T>,
      on: <T,>(type: string, h: (p: T) => void) => {
        const set = subs.get(type) ?? new Set();
        set.add(h as (p: unknown) => void);
        subs.set(type, set);
        return () => set.delete(h as (p: unknown) => void);
      },
      onLink: () => () => {},
      linkStatus: () => 'connected'
    };
    return { t, emit: (type: string, p: unknown) => subs.get(type)?.forEach((h) => h(p)) };
  }

  it('comes from surface:list and surface:changed, is answered with Face ID, and leaves when answered', async () => {
    const { t, emit } = transport({
      'surface:list': () => ({ ok: true, value: { surfaces: [surface()] } }),
      'post:list': () => ({ ok: true, value: { posts: [] } })
    });
    const answer = vi.fn(async () => null);
    const store = createMobileInbox(t, { now: () => 1000, visible: () => false, approvals: { answer } });
    store.start();
    await new Promise((r) => setTimeout(r, 0));
    expect(store.inbox.needs.map((r) => r.kind)).toEqual(['consent']);
    expect(store.canApprove).toBe(true);

    const row = store.inbox.needs[0];
    if (row.kind !== 'consent') throw new Error('not a consent row');
    expect(await store.answerConsent(row.consent, true)).toBeNull();
    expect(answer).toHaveBeenCalledWith({ id: 'beagle-consent-3', ownerProcessId: 'p-build', via: null }, true);
    expect(store.inbox.needs).toEqual([]);

    // Another one is pushed, and the session server takes it down (answered at the computer, or timed out).
    emit('surface:changed', { surface: surface({ id: 'beagle-consent-4' }) });
    expect(store.inbox.needs.map((r) => r.key)).toEqual(['consent:p-build/beagle-consent-4']);
    emit('surface:removed', { ownerProcessId: 'p-build', id: 'beagle-consent-4', reason: 'answered' });
    expect(store.inbox.needs).toEqual([]);
    store.stop();
  });

  it('a refused answer stays on the card, in words', async () => {
    const { t } = transport({ 'surface:list': () => ({ ok: true, value: { surfaces: [surface()] } }) });
    const store = createMobileInbox(t, { now: () => 1000, visible: () => false, approvals: { answer: async () => 'Cancelled.' } });
    store.start();
    await new Promise((r) => setTimeout(r, 0));
    const row = store.inbox.needs[0];
    if (row.kind !== 'consent') throw new Error('not a consent row');
    expect(await store.answerConsent(row.consent, true)).toBe('Cancelled.');
    expect(store.rowStatus(row.key)?.error).toBe('Cancelled.');
    expect(store.inbox.needs).toHaveLength(1);
    store.stop();
  });

  it('without approvals (the dev server) a consent card says to answer it at the computer', async () => {
    const { t } = transport({ 'surface:list': () => ({ ok: true, value: { surfaces: [surface()] } }) });
    const store = createMobileInbox(t, { now: () => 1000, visible: () => false });
    store.start();
    await new Promise((r) => setTimeout(r, 0));
    expect(store.canApprove).toBe(false);
    const row = store.inbox.needs[0];
    if (row.kind !== 'consent') throw new Error('not a consent row');
    expect(await store.answerConsent(row.consent, true)).toMatch(/your computer/);
    store.stop();
  });
});
