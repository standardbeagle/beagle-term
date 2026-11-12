import { describe, it, expect } from 'vitest';
import {
  isTerminalFocused,
  isTerminalEscapeChord,
  shouldYieldToTerminal,
  terminalTakesKey,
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

/**
 * The terminal's own key filter (xterm's custom key handler). The inline terminal used to refuse
 * Escape here — taking it as "leave the terminal" — so no program ever received ESC: Claude Code
 * could not be interrupted and vim could not leave insert mode. It also refused every global
 * binding, which App's dispatcher had already yielded, so those keys reached nobody.
 */
describe('terminalTakesKey', () => {
  it('takes Escape: it is program input (vim, Claude Code), not a way out of the terminal', () => {
    expect(terminalTakesKey(key('Escape'))).toBe(true);
  });

  it.each([
    ['c', { ctrlKey: true }],
    ['w', { ctrlKey: true }],
    ['b', { ctrlKey: true }],
    ['t', { ctrlKey: true }],
    ['/', { ctrlKey: true }],
    ['1', { ctrlKey: true }],
    ['Tab', { ctrlKey: true }],
    ['ArrowLeft', { ctrlKey: true }],
    ['F1', {}]
  ])('takes %s, which the app yields to a focused terminal', (k, mods) => {
    expect(terminalTakesKey(key(k, mods))).toBe(true);
  });

  it(`refuses only ${TERMINAL_ESCAPE_CHORD}, the app's way out`, () => {
    expect(terminalTakesKey(key('Tab', { ctrlKey: true, shiftKey: true }))).toBe(false);
  });

  // The two halves of one rule: whatever the window yields to a focused terminal, the terminal
  // takes. A key in neither set is a dead key.
  it.each([
    ['Escape', {}],
    ['b', { ctrlKey: true }],
    ['Tab', { ctrlKey: true, shiftKey: true }]
  ])('agrees with shouldYieldToTerminal for %s', (k, mods) => {
    const ev = key(k, mods);
    expect(terminalTakesKey(ev)).toBe(shouldYieldToTerminal(ev, docWithFocus(true)));
  });
});
