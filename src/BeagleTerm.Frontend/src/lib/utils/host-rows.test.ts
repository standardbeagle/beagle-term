import { describe, it, expect, vi } from 'vitest';

vi.mock('$lib/stores/connection.svelte', () => ({
  LOCAL_CONNECTION_KEY: 'local',
  connectionStore: { connectionStates: new Map(), getConnectionState: () => undefined },
  processConnectionKey: () => 'local'
}));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: { desktops: [] } }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers: new Map() } }));
vi.mock('$lib/stores/host-desktops.svelte', () => ({ hostDesktopsStore: { listings: {} } }));
vi.mock('$lib/stores/shutdown-alerts.svelte', () => ({ shutdownAlerts: { get: () => undefined } }));
vi.mock('./connection-summary', () => ({
  hostLabelOf: (k: string, l?: string) => l ?? k,
  isHostDown: (s: string) => s === 'disconnected' || s === 'failed',
  hostNote: (_label: string, f: { state: string }) =>
    f.state === 'disconnected'
      ? { phrases: [], tone: 'err', acts: [{ act: 'reconnect', label: 'Reconnect' }, { act: 'diagnose', label: 'Diagnose…' }] }
      : f.state === 'reconnecting'
        ? { phrases: [], tone: 'warn', acts: [{ act: 'reconnect-now', label: 'Try now' }, { act: 'cancel', label: 'Cancel' }] }
        : { phrases: [], tone: 'warn', acts: [] }
}));

import { buildHostRow, buildHostRows, type HostRowFacts } from './host-rows';

const base: HostRowFacts = {
  key: 'me@box:22', label: 'box', state: 'connected', openDesktops: 0, notOpen: null, sessions: 0, listing: undefined
};

describe('buildHostRow', () => {
  it('counts what is open here and what is not (§4.2)', () => {
    expect(buildHostRow({ ...base, openDesktops: 1, notOpen: 1, listing: 'ok' }).phrases).toEqual(['1 open', '1 not open here']);
    expect(buildHostRow({ ...base, notOpen: 0, listing: 'ok' }).phrases).toEqual(['no desktops']);
    expect(buildHostRow({ ...base }).phrases).toEqual(['connected']);
  });

  it('says a host replaces its server when idle, until it does', () => {
    expect(buildHostRow({ ...base, openDesktops: 2, replacesWhenIdle: true }).phrases).toEqual(['2 open', 'replaces when idle']);
    expect(buildHostRow({ ...base, state: 'disconnected', replacesWhenIdle: true }).phrases).not.toContain('replaces when idle');
  });

  it('offers Disconnect on a connected host, and nowhere else (§4.2)', () => {
    expect(buildHostRow({ ...base }).acts).toEqual([{ act: 'disconnect', label: 'Disconnect…' }]);
    expect(buildHostRow({ ...base, state: 'disconnected' }).acts.map((a) => a.act)).not.toContain('disconnect');
    expect(buildHostRow({ ...base, key: 'local', label: 'This PC' }).acts).toEqual([]);
  });

  it('says the local host has desktops open, never that it is unreachable', () => {
    const row = buildHostRow({ ...base, key: 'local', label: 'This PC', openDesktops: 2 });
    expect(row.phrases).toEqual(['2 desktops open']);
    expect(row.acts).toEqual([]);
    expect(row.canCreate).toBe(true);
  });

  it('a down host keeps its sessions and offers Reconnect, not Diagnose', () => {
    const row = buildHostRow({ ...base, state: 'disconnected', sessions: 2, listing: 'unreachable' });
    expect(row.phrases).toEqual(['unreachable', '2 sessions kept']);
    expect(row.acts.map((a) => a.act)).toEqual(['reconnect']);
    expect(row.status).toBe('unreachable');
    expect(row.canCreate).toBe(false);
  });

  it('a reconnecting host says which try, and offers Cancel', () => {
    const row = buildHostRow({ ...base, state: 'reconnecting', attempt: 3, maxAttempts: 5 });
    expect(row.phrases).toEqual(['reconnecting', 'try 3 of 5']);
    expect(row.acts.map((a) => a.act)).toEqual(['reconnect-now', 'cancel']);
  });

  it('names a listing still being asked, and one that cannot own desktops', () => {
    expect(buildHostRow({ ...base, listing: 'loading' }).status).toBe('checking…');
    expect(buildHostRow({ ...base, listing: 'unsupported' }).status).toBe('cannot own desktops yet');
    expect(buildHostRow({ ...base, listing: 'unsupported' }).canCreate).toBe(false);
    expect(buildHostRow({ ...base, listing: 'ok' }).canCreate).toBe(true);
  });
});

describe('buildHostRows', () => {
  it('puts this PC first, then hosts by name', () => {
    const rows = buildHostRows([
      { ...base, key: 'z', label: 'zeta' },
      { ...base, key: 'local', label: 'This PC' },
      { ...base, key: 'a', label: 'alpha' }
    ]);
    expect(rows.map((r) => r.key)).toEqual(['local', 'a', 'z']);
  });
});
