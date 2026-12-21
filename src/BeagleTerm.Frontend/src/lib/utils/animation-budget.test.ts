import { describe, expect, it } from 'vitest';
import { budgetApplies, sweepAnimations, ANIMATION_BUDGET_MS } from './animation-budget';

function anim(opts: { iterations?: number; time?: number | null; state?: string; exempt?: boolean }) {
  const a = {
    playState: opts.state ?? 'running',
    currentTime: opts.time === undefined ? ANIMATION_BUDGET_MS + 1 : opts.time,
    paused: false,
    effect: {
      getTiming: () => ({ iterations: opts.iterations ?? Infinity }),
      target: { closest: (sel: string) => (opts.exempt && sel === '[data-animate]' ? {} : null) } as unknown as Element,
    },
    pause() { this.paused = true; this.playState = 'paused'; },
  };
  return a;
}

describe('sweepAnimations', () => {
  it('stops a loop that has run past its budget, on its first frame', () => {
    const a = anim({});
    expect(sweepAnimations([a])).toBe(1);
    expect(a.paused).toBe(true);
    expect(a.currentTime).toBe(0);
  });

  it('leaves a loop inside its budget, a finite animation, a paused one and an exempt one', () => {
    const young = anim({ time: ANIMATION_BUDGET_MS - 1 });
    const finite = anim({ iterations: 3 });
    const paused = anim({ state: 'paused' });
    const exempt = anim({ exempt: true });
    expect(sweepAnimations([young, finite, paused, exempt])).toBe(0);
    expect([young, finite, paused, exempt].some((a) => a.paused)).toBe(false);
  });
});

describe('budgetApplies', () => {
  it('leaves every loop running in the full tier: there is power and CPU to spare, and the tier is the guard', () => {
    expect(budgetApplies('full')).toBe(false);
  });

  it('stops loops where the tier is calm or static, and before the host has said (an older host)', () => {
    expect(budgetApplies('calm')).toBe(true);
    expect(budgetApplies('static')).toBe(true);
    expect(budgetApplies(null)).toBe(true);
  });
});
