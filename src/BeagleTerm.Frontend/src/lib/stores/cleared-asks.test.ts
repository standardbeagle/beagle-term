// @vitest-environment happy-dom
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { clearedAsks, MAX_CLEARED_ASKS } from './cleared-asks.svelte';

beforeEach(() => clearedAsks.reset());

describe('the asks this window cleared', () => {
  it('names one ask, and outlives a page reload', async () => {
    clearedAsks.clear('auth:a1');
    expect([clearedAsks.has('auth:a1'), clearedAsks.has('auth:a2')]).toEqual([true, false]);
    vi.resetModules();
    const reloaded = (await import('./cleared-asks.svelte')).clearedAsks;
    expect([reloaded.has('auth:a1'), reloaded.has('auth:a2')]).toEqual([true, false]);
  });

  it('shows again what is restored, also after a reload', async () => {
    clearedAsks.clear('a');
    clearedAsks.clear('b');
    clearedAsks.restore(['a']);
    vi.resetModules();
    const reloaded = (await import('./cleared-asks.svelte')).clearedAsks;
    expect([clearedAsks.has('a'), reloaded.has('a'), reloaded.has('b')]).toEqual([false, false, true]);
  });

  it('is bounded, oldest out first', () => {
    for (let i = 0; i <= MAX_CLEARED_ASKS; i++) clearedAsks.clear(`k${i}`);
    expect([clearedAsks.has('k0'), clearedAsks.has('k1'), clearedAsks.has(`k${MAX_CLEARED_ASKS}`)]).toEqual([false, true, true]);
  });

  it('starts empty from storage it cannot read', async () => {
    sessionStorage.setItem('beagleterm-cleared-asks', '{not json');
    vi.resetModules();
    expect((await import('./cleared-asks.svelte')).clearedAsks.has('k')).toBe(false);
  });
});
