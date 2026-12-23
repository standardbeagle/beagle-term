import { describe, it, expect } from 'vitest';

describe('withConnectElapsed', () => {
  it('says how long a connect has been going, in a still line', async () => {
    const { withConnectElapsed } = await import('./placeholder');
    expect(withConnectElapsed('Connecting to build…', null)).toBe('Connecting to build…');
    expect(withConnectElapsed('Connecting to build…', 400)).toBe('Connecting to build…');
    expect(withConnectElapsed('Connecting to build…', 4200)).toBe('Connecting to build… 4s');
    expect(withConnectElapsed('Connecting to build…', 125_000)).toBe('Connecting to build… 2m 5s');
  });
});

describe('getPlaceholder while the link to the backend is down', () => {
  it('does not ask for a command that cannot run', async () => {
    const { getPlaceholder, LINK_DOWN_PLACEHOLDER } = await import('./placeholder');
    expect(getPlaceholder(true, null, 0, 'session', true)).toBe(LINK_DOWN_PLACEHOLDER);
    expect(getPlaceholder(true, null, 1, 'session', true)).toBe(LINK_DOWN_PLACEHOLDER);
    expect(getPlaceholder(true, null, 0)).toBe('Enter command...');
    // No session here: what is in front still says more.
    expect(getPlaceholder(false, null, 0, 'chat', true)).toContain('chat');
  });
});
