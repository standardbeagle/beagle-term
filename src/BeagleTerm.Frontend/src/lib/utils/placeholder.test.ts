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
