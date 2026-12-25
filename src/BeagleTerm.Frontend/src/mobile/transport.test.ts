import { afterEach, describe, it, expect, vi } from 'vitest';
import { mobileRoute } from '../../vite.config';
import { MAY_NOT_ANSWER, planAccess } from '$lib/stores/plan-access.svelte';
import { pairedTransport, sessionStateOf, gateOf } from './paired-transport';

afterEach(() => vi.unstubAllGlobals());

describe('paired transport', () => {
  it('lets the device move work only when its host says so, whatever its scopes', async () => {
    planAccess.ofDevice(true);
    const t = pairedTransport(async () => 'ok');
    expect(planAccess.mayMove).toBe(false);
    const answers = async (body: unknown) => {
      vi.stubGlobal('fetch', async () => new Response(JSON.stringify(body), { status: 200 }));
      await t.scopes();
      return planAccess.mayMove;
    };
    expect(await answers({ scopes: ['observe', 'agents'], mayMovePlan: true })).toBe(true);
    expect(await answers({ scopes: ['observe', 'agents'], mayMovePlan: false })).toBe(false);
    // An older host does not say.
    expect(await answers({ scopes: ['observe', 'agents'] })).toBe(false);
    expect(planAccess.isRefused).toBe(true);
  });

  it('is told by its host whether it may answer what an agent asks, and says so when it is not told', async () => {
    const t = pairedTransport(async () => 'ok');
    expect(planAccess.mayNotAnswer).toContain("hasn't said yet");
    const answers = async (body: unknown) => {
      vi.stubGlobal('fetch', async () => new Response(JSON.stringify(body), { status: 200 }));
      await t.scopes();
      return planAccess.mayNotAnswer;
    };
    expect(await answers({ scopes: ['observe'], mayMovePlan: false, mayAnswerPrompt: true })).toBeNull();
    expect(await answers({ scopes: ['observe', 'respond'], mayMovePlan: false, mayAnswerPrompt: false })).toBe(MAY_NOT_ANSWER);
    expect(await answers({ scopes: ['observe', 'respond'], mayMovePlan: false })).toContain("hasn't said yet");
  });

  it('keeps the last answer while the computer cannot be reached, and blames no setting before the first', async () => {
    const t = pairedTransport(async () => 'ok');
    const offline = async () => { throw new TypeError('offline'); };
    vi.stubGlobal('fetch', offline);
    await t.scopes();
    expect([planAccess.mayMove, planAccess.isRefused]).toEqual([false, false]);
    vi.stubGlobal('fetch', async () => new Response(JSON.stringify({ scopes: ['agents'], mayMovePlan: true }), { status: 200 }));
    await t.scopes();
    vi.stubGlobal('fetch', offline);
    await t.scopes();
    expect([planAccess.mayMove, planAccess.isRefused]).toEqual([true, false]);
  });

  it('reads a device session: ok is ready, unpaired asks to pair, offline is a retry', () => {
    expect(sessionStateOf('ok')).toEqual({ kind: 'ready' });
    expect(sessionStateOf('unpaired').kind).toBe('unpaired');
    expect(sessionStateOf('offline').kind).toBe('error');
  });

  it('gates every reconnect on the device session: ok connects, offline waits, unpaired stops', () => {
    expect(gateOf('ok')).toBe('connect');
    expect(gateOf('offline')).toBe('wait');
    expect(gateOf('unpaired')).toBe('stop');
  });

  it('never opens the wire for a phone that is not paired', async () => {
    const t = pairedTransport(async () => 'unpaired');
    expect((await t.start()).kind).toBe('unpaired');
    // The wire was never loaded, so nothing can be asked over it.
    expect(() => t.on('post:changed', () => {})).toThrow(/before start/);
    expect(t.linkStatus()).toBe('connecting');
  });
});

describe('the /m/ route on the dev server', () => {
  it('serves mobile.html at /m and /m/, keeping the query, and nothing else under /m', () => {
    expect(mobileRoute('/m')).toBe('/mobile.html');
    expect(mobileRoute('/m/')).toBe('/mobile.html');
    expect(mobileRoute('/m/?debug=1')).toBe('/mobile.html?debug=1');
    expect(mobileRoute('/m/assets/x.js')).toBe('/m/assets/x.js');
    expect(mobileRoute('/mx')).toBe('/mx');
    expect(mobileRoute('/')).toBe('/');
  });
});
