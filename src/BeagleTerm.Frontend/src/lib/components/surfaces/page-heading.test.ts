// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { pageHeading, saysTitle } from './page-heading';

describe('the title a page says itself', () => {
  it('is its first heading, as it reads', () => {
    expect(pageHeading('<!doctype html><title>Plan</title><h1>Order <em>import</em>:\n the plan</h1><h2>Steps</h2>')).toBe('Order import: the plan');
    expect(pageHeading('<p>no heading</p>')).toBeNull();
    expect(pageHeading('<h1> </h1>')).toBeNull();
  });

  it('is the same title whatever its spaces, case and last mark', () => {
    expect(saysTitle('Order import: the plan', 'order import:  the plan.')).toBe(true);
    expect(saysTitle('Order import', 'Order import: the plan')).toBe(false);
    expect(saysTitle(null, 'Plan')).toBe(false);
  });
});
