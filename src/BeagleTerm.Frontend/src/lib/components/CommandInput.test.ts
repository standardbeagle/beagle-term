import { describe, it, expect } from 'vitest';
import { getPlaceholder, frontKindOf } from '$lib/utils/placeholder';

describe('frontKindOf', () => {
  it('names a tile a terminal, a PowerShell process a session, and nothing as none', () => {
    expect(frontKindOf({ type: 'pty' })).toBe('terminal');
    expect(frontKindOf({ type: 'powershell' })).toBe('session');
    expect(frontKindOf(null)).toBe('none');
    expect(frontKindOf(undefined)).toBe('none');
  });
});

describe('getPlaceholder', () => {
  it('returns "Connecting..." when not ready and no connectionStatus', () => {
    expect(getPlaceholder(false, null, 0)).toBe('Connecting...');
  });

  it('returns connectionStatus when not ready and connectionStatus is set', () => {
    expect(getPlaceholder(false, 'Deploying session server...', 0)).toBe(
      'Deploying session server...',
    );
  });

  it('returns "Enter command..." when ready and not executing', () => {
    expect(getPlaceholder(true, null, 0)).toBe('Enter command...');
  });

  it('returns running message when one command is executing', () => {
    expect(getPlaceholder(true, null, 1)).toBe(
      'Running... (type to queue, Ctrl+C to cancel)',
    );
  });

  it('returns queue count when multiple commands are executing', () => {
    expect(getPlaceholder(true, null, 3)).toBe(
      'Running 3 commands... (type to queue more)',
    );
  });

  it('never says "Connecting..." for a front that is not a session waiting to connect', () => {
    // A tile in front, or nothing in front, has no connect to end the state: saying
    // "Connecting..." there left the input disabled on it for good.
    expect(getPlaceholder(false, null, 0, 'terminal')).not.toContain('Connecting');
    expect(getPlaceholder(false, null, 0, 'none')).not.toContain('Connecting');
    expect(getPlaceholder(false, null, 0, 'session')).toBe('Connecting...');
    // A real connect's own stage message still wins.
    expect(getPlaceholder(false, 'Deploying session server...', 0, 'terminal')).toBe('Deploying session server...');
  });

  it('ignores connectionStatus when session is ready', () => {
    expect(getPlaceholder(true, 'Deploying session server...', 0)).toBe(
      'Enter command...',
    );
  });
});
