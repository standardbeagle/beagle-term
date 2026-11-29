import { describe, expect, it } from 'vitest';
import { confirmShutdownDesktop } from './desktop-shutdown';

function run(answers: boolean[], results: boolean[]) {
  const asked: string[] = [];
  const calls: (boolean | undefined)[] = [];
  const done = confirmShutdownDesktop({ id: 'd', name: 'demo', processCount: 2 }, {
    confirm: (m) => { asked.push(m); return answers.shift() ?? false; },
    shutdown: async (_id, force) => { calls.push(force); return results.shift() ?? false; }
  });
  return { done, asked, calls };
}

describe('confirmShutdownDesktop', () => {
  it('asks once, naming what it ends, and stops there when declined', async () => {
    const r = run([false], []);
    expect(await r.done).toBe(false);
    expect(r.asked).toHaveLength(1);
    expect(r.asked[0]).toContain('2 processes');
    expect(r.calls).toEqual([]);
  });

  it('shuts down without force when the stop succeeds', async () => {
    const r = run([true], [true]);
    expect(await r.done).toBe(true);
    expect(r.calls).toEqual([undefined]);
  });

  it('offers force only after a failed stop, as a second question', async () => {
    const r = run([true, true], [false, true]);
    expect(await r.done).toBe(true);
    expect(r.asked).toHaveLength(2);
    expect(r.calls).toEqual([undefined, true]);
  });
});
