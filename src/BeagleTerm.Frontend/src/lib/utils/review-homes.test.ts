import { describe, expect, it, vi } from 'vitest';
import { openReviewHome, registerReviewHome } from './review-homes';

describe('review homes', () => {
  it('opens the home a component registered, and nothing once it is gone', () => {
    const open = vi.fn();
    const unregister = registerReviewHome('owner-a', open);
    expect(openReviewHome('owner-a')).toBe(true);
    expect(open).toHaveBeenCalledTimes(1);
    expect(openReviewHome('p-terminal')).toBe(false);
    unregister();
    expect(openReviewHome('owner-a')).toBe(false);
    expect(open).toHaveBeenCalledTimes(1);
  });

  it('an old unregister does not remove a newer registration', () => {
    const first = registerReviewHome('owner-b', () => {});
    const second = vi.fn();
    registerReviewHome('owner-b', second);
    first();
    expect(openReviewHome('owner-b')).toBe(true);
    expect(second).toHaveBeenCalledTimes(1);
  });
});
