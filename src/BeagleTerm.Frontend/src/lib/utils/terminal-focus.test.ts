import { describe, it, expect } from 'vitest';
import {
  isTerminalFocused,
  isTerminalEscapeChord,
  shouldYieldToTerminal,
  TERMINAL_ESCAPE_CHORD
} from './terminal-focus';

/**
 * Minimal stand-in for the parts of the DOM this reads: an activeElement whose `closest`
 * answers whether it sits inside an `.xterm` container.
 */
function docWithFocus(insideXterm: boolean | null): Document {
  if (insideXterm === null) return { activeElement: null } as unknown as Document;
  return {
    activeElement: {
      closest: (sel: string) => (sel === '.xterm' && insideXterm ? {} : null)
    }
  } as unknown as Document;
}

function key(k: string, mods: Partial<KeyboardEvent> = {}): KeyboardEvent {
  return {
    key: k,
    ctrlKey: false,
    shiftKey: false,
    altKey: false,
    metaKey: false,
    ...mods
  } as KeyboardEvent;
}

describe('isTerminalFocused', () => {
  it('is true inside an xterm container', () => {
    expect(isTerminalFocused(docWithFocus(true))).toBe(true);
  });

  it('is false elsewhere', () => {
    expect(isTerminalFocused(docWithFocus(false))).toBe(false);
  });

  // A global key handler runs on every keystroke, including while the document is tearing down.
  // Throwing there would break every shortcut at once, so a missing/odd activeElement is "no".
  it('is false, not a throw, when there is no activeElement', () => {
    expect(isTerminalFocused(docWithFocus(null))).toBe(false);
  });

  it('is false, not a throw, when activeElement has no closest()', () => {
    const doc = { activeElement: {} } as unknown as Document;
    expect(isTerminalFocused(doc)).toBe(false);
  });
});

describe('escape chord', () => {
  it(`recognises ${TERMINAL_ESCAPE_CHORD}`, () => {
    expect(isTerminalEscapeChord(key('Tab', { ctrlKey: true, shiftKey: true }))).toBe(true);
  });

  it('does not fire for Ctrl+Tab alone', () => {
    expect(isTerminalEscapeChord(key('Tab', { ctrlKey: true }))).toBe(false);
  });

  it('does not fire when other modifiers are held', () => {
    expect(isTerminalEscapeChord(key('Tab', { ctrlKey: true, shiftKey: true, altKey: true }))).toBe(false);
  });
});

describe('shouldYieldToTerminal', () => {
  const inTerm = docWithFocus(true);
  const outside = docWithFocus(false);

  // The whole point: these are terminal input, not app shortcuts.
  it.each([
    ['Escape', {}],
    ['c', { ctrlKey: true }],
    ['l', { ctrlKey: true }],
    ['w', { ctrlKey: true }],
    ['b', { ctrlKey: true }],
    ['t', { ctrlKey: true }],
    ['/', { ctrlKey: true }],
    ['1', { ctrlKey: true }],
    ['Tab', { ctrlKey: true }],
    ['ArrowLeft', { ctrlKey: true }]
  ])('yields %s to a focused terminal', (k, mods) => {
    expect(shouldYieldToTerminal(key(k, mods), inTerm)).toBe(true);
  });

  // Otherwise a keyboard user who focuses a pane can never leave it.
  it('never yields the escape chord', () => {
    expect(shouldYieldToTerminal(key('Tab', { ctrlKey: true, shiftKey: true }), inTerm)).toBe(false);
  });

  it('never yields when no terminal is focused', () => {
    expect(shouldYieldToTerminal(key('w', { ctrlKey: true }), outside)).toBe(false);
    expect(shouldYieldToTerminal(key('Escape'), outside)).toBe(false);
  });
});
