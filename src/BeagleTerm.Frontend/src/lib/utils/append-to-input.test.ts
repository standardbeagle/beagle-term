import { describe, expect, it } from 'vitest';
import { appendToInput } from './append-to-input';

describe('appendToInput', () => {
  it('adds the text as an argument of its own', () => {
    expect(appendToInput('', '/a ')).toBe('/a ');
    expect(appendToInput('cat', '/a ')).toBe('cat /a ');
    expect(appendToInput('cat ', '/a ')).toBe('cat /a ');
  });
});
