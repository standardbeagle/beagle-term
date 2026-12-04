import { describe, expect, it } from 'vitest';
import { createPtyTypeahead } from './pty-typeahead';

describe('pty typeahead', () => {
  it('hands over what was typed, in order, once', () => {
    const t = createPtyTypeahead();
    t.hold('echo ');
    t.hold('hi\r');
    expect(t.take()).toEqual({ data: 'echo hi\r', dropped: false });
    expect(t.take()).toEqual({ data: '', dropped: false });
  });

  it('keeps what fits and says the rest was dropped', () => {
    const t = createPtyTypeahead(5);
    t.hold('abc');
    t.hold('defg');
    t.hold('h');
    expect(t.take()).toEqual({ data: 'abcde', dropped: true });
    t.hold('x');
    expect(t.take()).toEqual({ data: 'x', dropped: false });
  });

  it('puts handed-over keys ahead of what was typed here, within the same bound', () => {
    const t = createPtyTypeahead(6);
    t.hold('cd');
    t.prepend('ls\r');
    expect(t.peek()).toBe('ls\rcd');
    t.prepend('abc');
    expect(t.take()).toEqual({ data: 'abcls\r', dropped: true });
  });
});
