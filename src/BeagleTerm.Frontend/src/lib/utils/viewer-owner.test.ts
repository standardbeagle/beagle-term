import { describe, it, expect } from 'vitest';
import { viewerOwnerState } from './viewer-owner';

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
