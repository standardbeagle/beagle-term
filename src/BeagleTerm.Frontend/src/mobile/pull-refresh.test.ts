// @vitest-environment happy-dom
import { describe, it, expect, vi } from 'vitest';
import { pullDistance, pullPhase, pullToRefresh, PULL_MAX_PX, PULL_TRIGGER_PX } from './pull-refresh';

const touch = (type: string, y?: number) => {
  const e = new Event(type) as Event & { touches: Array<{ clientY: number }> };
  e.touches = y === undefined ? [] : [{ clientY: y }];
  return e;
};

describe('pull to refresh', () => {
  it('resists, caps, and arms past the trigger', () => {
    expect(pullDistance(-20)).toBe(0);
    expect(pullDistance(40)).toBe(20);
    expect(pullDistance(10_000)).toBe(PULL_MAX_PX);
    expect(pullPhase(0)).toBe('idle');
    expect(pullPhase(PULL_TRIGGER_PX - 1)).toBe('pulling');
    expect(pullPhase(PULL_TRIGGER_PX)).toBe('armed');
  });

  it('refreshes on release past the trigger at the top of the list, and not from a scrolled list', async () => {
    const node = document.createElement('div');
    const onRefresh = vi.fn(async () => {});
    const phases: string[] = [];
    const action = pullToRefresh(node, { onRefresh, onPull: (_d, p) => phases.push(p) });
    node.dispatchEvent(touch('touchstart', 100));
    node.dispatchEvent(touch('touchmove', 100 + PULL_TRIGGER_PX * 3));
    node.dispatchEvent(touch('touchend'));
    expect(onRefresh).toHaveBeenCalledOnce();
    expect(phases).toContain('armed');
    expect(phases).toContain('refreshing');

    await Promise.resolve();
    Object.defineProperty(node, 'scrollTop', { value: 50, configurable: true });
    node.dispatchEvent(touch('touchstart', 100));
    node.dispatchEvent(touch('touchmove', 400));
    node.dispatchEvent(touch('touchend'));
    expect(onRefresh).toHaveBeenCalledOnce();
    action.destroy();
  });

  it('a drag that scrolls a long text inside a card back up refreshes nothing', () => {
    const node = document.createElement('div');
    const text = node.appendChild(document.createElement('div'));
    const onRefresh = vi.fn(async () => {});
    const action = pullToRefresh(node, { onRefresh, onPull: () => {} });
    Object.defineProperty(text, 'scrollTop', { value: 40, configurable: true });
    const start = touch('touchstart', 100);
    Object.defineProperty(start, 'target', { value: text });
    node.dispatchEvent(start);
    node.dispatchEvent(touch('touchmove', 100 + PULL_TRIGGER_PX * 3));
    node.dispatchEvent(touch('touchend'));
    expect(onRefresh).not.toHaveBeenCalled();
    action.destroy();
  });

  it('a short pull springs back without refreshing', () => {
    const node = document.createElement('div');
    const onRefresh = vi.fn(async () => {});
    pullToRefresh(node, { onRefresh, onPull: () => {} });
    node.dispatchEvent(touch('touchstart', 100));
    node.dispatchEvent(touch('touchmove', 120));
    node.dispatchEvent(touch('touchend'));
    expect(onRefresh).not.toHaveBeenCalled();
  });
});
