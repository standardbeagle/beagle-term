import { describe, it, expect } from 'vitest';
import { putBackUnsent } from './put-back-unsent';

describe('putBackUnsent', () => {
  it.each([
    ['', 'first'],
    ['  \n', 'first'],
    ['second', 'first\n\nsecond'],
    ['second\nline ', 'first\n\nsecond\nline ']
  ])('with %j typed since', (typed, expected) => {
    const composer = { inputValue: typed };
    putBackUnsent(composer, 'first');
    expect(composer.inputValue).toBe(expected);
  });
});
