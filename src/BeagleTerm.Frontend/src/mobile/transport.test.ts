import { describe, it, expect } from 'vitest';
import { mobileRoute } from '../../vite.config';
import { pairedTransport, sessionStateOf, gateOf } from './paired-transport';

describe('paired transport', () => {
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
