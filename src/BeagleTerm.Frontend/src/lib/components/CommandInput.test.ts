import { describe, it, expect } from 'vitest';
import { getPlaceholder } from '$lib/utils/placeholder';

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

  it('a submitted command that has not started yet reads as running, not idle', () => {
    expect(getPlaceholder(true, null, 0, 1)).toBe(
      'Running... (type to queue, Ctrl+C to cancel)',
    );
    expect(getPlaceholder(true, null, 1, 2)).toBe(
      'Running 3 commands... (type to queue more)',
    );
  });

  it('ignores connectionStatus when session is ready', () => {
    expect(getPlaceholder(true, 'Deploying session server...', 0)).toBe(
      'Enter command...',
    );
  });
});
