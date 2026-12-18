import { describe, it, expect } from 'vitest';
import { viewerOwnerState, type ViewerHostLookup } from './viewer-owner';

/**
 * After a reload a viewer opened from a terminal (`beaglectl viewer open logo.png`) mounted before
 * its owner's session was bound, asked for the file with no session, and got a media URL the
 * file server refuses — "Could not load logo.png". It waits for the owner now.
 */
describe('viewerOwnerState', () => {
  const ps = { id: 'proc-ps', type: 'powershell' as const, name: 'PowerShell' };

  it('waits for an owner on the desktop whose session is not up yet (a restored tab)', () => {
    expect(viewerOwnerState([{ ...ps, sessionManagerId: undefined }], 'proc-ps'))
      .toEqual({ kind: 'waiting', ownerName: 'PowerShell' });
  });

  it('reads through the owner session once it is bound', () => {
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-1' }], 'proc-ps'))
      .toEqual({ kind: 'ready', sessionId: 'sm-1' });
  });

  it('does not wait for an owner that is gone, never connects, or was never named', () => {
    expect(viewerOwnerState([], 'proc-gone')).toEqual({ kind: 'ready', sessionId: null });
    expect(viewerOwnerState([{ id: 'a', type: 'agent', name: 'claude' }], 'a'))
      .toEqual({ kind: 'ready', sessionId: null });
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-1' }], undefined))
      .toEqual({ kind: 'ready', sessionId: null });
  });
});

/**
 * A viewer's durable binding is its owner's process id and the file's host, never a session-manager
 * id: after a daemon handover both viewer panels on a desktop asked through an id minted before it and
 * showed "Session '…' is not registered." for good. The session is re-resolved from live state.
 */
describe('viewerOwnerState re-resolves the session from live state', () => {
  const ps = { id: 'proc-ps', type: 'powershell' as const, name: 'PowerShell' };
  const host = { kind: 'wsl' as const, uri: 'wsl://Ubuntu' };
  function lookup(live: Record<string, string | undefined>, onHost: Record<string, string> = {}): ViewerHostLookup {
    return {
      isLive: (id) => live[id] === 'connected',
      hostKeyOf: (src) => (src && src.kind !== 'local' && src.uri ? `key:${src.uri}` : undefined),
      liveOn: (key) => onHost[key],
      hostLabel: (key) => `label(${key})`
    };
  }

  it('waits, naming the host, while the owner holds a session id this page no longer has (a handover)', () => {
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-dead' }], 'proc-ps', lookup({}), host))
      .toEqual({ kind: 'waiting', ownerName: 'label(key:wsl://Ubuntu)' });
  });

  it('waits while the owner session is reconnecting, and reads through it once it is up again', () => {
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-1' }], 'proc-ps', lookup({ 'sm-1': 'reconnecting' }), host).kind)
      .toBe('waiting');
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-1' }], 'proc-ps', lookup({ 'sm-1': 'connected' }), host))
      .toEqual({ kind: 'ready', sessionId: 'sm-1' });
  });

  it('reads through the owner\'s NEW session once it rebinds', () => {
    expect(viewerOwnerState([{ ...ps, sessionManagerId: 'sm-new' }], 'proc-ps', lookup({ 'sm-new': 'connected' }), host))
      .toEqual({ kind: 'ready', sessionId: 'sm-new' });
  });

  it('an owner that is gone falls back to a live session on the file\'s host, never this machine', () => {
    expect(viewerOwnerState([], 'proc-gone', lookup({}, { 'key:wsl://Ubuntu': 'sm-other' }), host))
      .toEqual({ kind: 'ready', sessionId: 'sm-other' });
    expect(viewerOwnerState([], 'proc-gone', lookup({}), host))
      .toEqual({ kind: 'waiting', ownerName: 'label(key:wsl://Ubuntu)' });
  });

  it('a local file with no owner left still reads on this machine', () => {
    expect(viewerOwnerState([], 'proc-gone', lookup({}), undefined)).toEqual({ kind: 'ready', sessionId: null });
    expect(viewerOwnerState([], undefined, lookup({}), { kind: 'local' })).toEqual({ kind: 'ready', sessionId: null });
  });
});
