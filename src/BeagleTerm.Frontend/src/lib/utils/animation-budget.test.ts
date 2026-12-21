import { describe, expect, it } from 'vitest';
import { keepsWorkingIndicators, sweepAnimations, ANIMATION_BUDGET_MS } from './animation-budget';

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

describe('the working indicators in the full tier', () => {
  function named(name: string) { return Object.assign(anim({}), { animationName: name }); }

  it('keeps a working ring and orb turning in the full tier, and only there', () => {
    expect(keepsWorkingIndicators('full')).toBe(true);
    for (const t of ['calm', 'static', null] as const) expect(keepsWorkingIndicators(t)).toBe(false);
    const ring = named('s-abc123-ring-spin');
    const orb = named('s-def456-orb-spin');
    expect(sweepAnimations([ring, orb], ANIMATION_BUDGET_MS, true)).toBe(0);
    expect(sweepAnimations([named('s-abc123-ring-spin'), named('orb-spin')], ANIMATION_BUDGET_MS, false)).toBe(2);
  });

  it('still stops every other loop in the full tier: a streaming cursor blinking for an hour is not worth its frames', () => {
    const cursor = named('s-cOcCoLAw71OE-blink');
    const spinner = named('spin');
    expect(sweepAnimations([cursor, spinner], ANIMATION_BUDGET_MS, true)).toBe(2);
  });
});
