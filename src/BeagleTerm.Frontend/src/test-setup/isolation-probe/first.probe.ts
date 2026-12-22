// Run only by vm-isolation.test.ts, in ONE worker, together with its twin (see there).
import { it, expect, vi } from 'vitest';
const calls = vi.hoisted(() => ({ n: 0 }));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => { calls.n++; fn?.(); } };
});
import { probeFlush } from './probe-mod';
it('this file\'s svelte mock reaches a source module that imports svelte', () => {
  let ran = false;
  probeFlush(() => { ran = true; });
  expect(calls.n).toBe(1);
  expect(ran).toBe(true);
});
