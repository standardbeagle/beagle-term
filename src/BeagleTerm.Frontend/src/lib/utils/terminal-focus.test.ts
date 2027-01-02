import { describe, it, expect } from 'vitest';
import {
  isTerminalFocused,
  isTerminalEscapeChord,
  shouldYieldToTerminal,
  terminalTakesKey,
  unclaimedTerminalKey,
  isTerminalPasteChord,
  isTerminalCopyChord,
  TERMINAL_ESCAPE_CHORD,
  isPaneNavChord,
  inPaneLayout,
  isPaneNavEvent,
  isDockChord
} from './terminal-focus';

/**
 * Ctrl+Shift+D / Ctrl+Shift+F send the front process to the dock and go into it. They are the
 * app's even inside a focused terminal — the process worth docking is usually the running program
 * that has the keyboard — and the terminal refuses them so the program never also receives them.
 * Every Alt+arrow stays the program's: Claude Code uses them (shells, subagents).
 */
describe('dock chord', () => {
  const mods = (k: string, m: Partial<KeyboardEvent> = {}) =>
    ({ key: k, ctrlKey: false, shiftKey: false, altKey: false, metaKey: false, target: null, ...m }) as unknown as KeyboardEvent;
  const terminalFocused = { activeElement: { closest: (sel: string) => (sel === '.xterm' ? {} : null) } } as unknown as Document;

  it('is Ctrl+Shift+D or Ctrl+Shift+F and nothing else', () => {
    // With Shift held the browser reports the capital letter.
    expect(isDockChord(mods('D', { ctrlKey: true, shiftKey: true }))).toBe(true);
    expect(isDockChord(mods('F', { ctrlKey: true, shiftKey: true }))).toBe(true);
    expect(isDockChord(mods('d', { ctrlKey: true, shiftKey: true }))).toBe(true);
    expect(isDockChord(mods('d', { ctrlKey: true }))).toBe(false);
    expect(isDockChord(mods('f', { ctrlKey: true }))).toBe(false);
    expect(isDockChord(mods('E', { ctrlKey: true, shiftKey: true }))).toBe(false);
    expect(isDockChord(mods('D', { ctrlKey: true, shiftKey: true, altKey: true }))).toBe(false);
    expect(isDockChord(mods('ArrowDown', { shiftKey: true, altKey: true }))).toBe(false);
  });

  it('is taken from a focused terminal, and the terminal does not also receive it', () => {
    for (const key of ['D', 'F']) {
      const ev = mods(key, { ctrlKey: true, shiftKey: true });
      expect(shouldYieldToTerminal(ev, terminalFocused)).toBe(false);
      expect(terminalTakesKey(ev)).toBe(false);
    }
  });

  it.each([
    ['Ctrl+D (EOF)', 'd', { ctrlKey: true }],
    ['Ctrl+E', 'e', { ctrlKey: true }],
    ['Ctrl+F', 'f', { ctrlKey: true }],
    ['Alt+Down', 'ArrowDown', { altKey: true }],
    ['Alt+Up', 'ArrowUp', { altKey: true }],
    ['Shift+Alt+Down', 'ArrowDown', { shiftKey: true, altKey: true }],
    ['Shift+Alt+Up', 'ArrowUp', { shiftKey: true, altKey: true }],
    ['Alt+Enter', 'Enter', { altKey: true }]
  ])('leaves %s inside a focused terminal to the program', (_name, key, m) => {
    const ev = mods(key, m as Partial<KeyboardEvent>);
    expect(shouldYieldToTerminal(ev, terminalFocused)).toBe(true);
    expect(terminalTakesKey(ev)).toBe(true);
  });
});

/** Alt+Arrow inside a shown pane layout is the app's pane navigation, even from a terminal. */
describe('pane navigation chord', () => {
  const inPanes = { closest: (sel: string) => (sel === '[data-pane-nav]' || sel === '.xterm' ? {} : null) };
  const elsewhere = { closest: () => null };
  const at = (target: unknown, k = 'ArrowLeft') =>
    ({ key: k, ctrlKey: false, shiftKey: false, altKey: true, metaKey: false, target }) as unknown as KeyboardEvent;
  const plain = (k: string, mods: Partial<KeyboardEvent> = {}) =>
    ({ key: k, ctrlKey: false, shiftKey: false, altKey: false, metaKey: false, ...mods }) as KeyboardEvent;
  const focusIn = { activeElement: inPanes } as unknown as Document;

  it('is Alt+Arrow with no other modifier', () => {
    expect(isPaneNavChord(plain('ArrowUp', { altKey: true }))).toBe(true);
    expect(isPaneNavChord(plain('ArrowUp', { altKey: true, ctrlKey: true }))).toBe(false);
    expect(isPaneNavChord(plain('ArrowUp'))).toBe(false);
    expect(isPaneNavChord(plain('a', { altKey: true }))).toBe(false);
  });

  it('counts only inside a pane layout', () => {
    expect(inPaneLayout(at(inPanes))).toBe(true);
    expect(inPaneLayout(at(elsewhere))).toBe(false);
    expect(inPaneLayout(at(null))).toBe(false);
    expect(isPaneNavEvent(at(inPanes))).toBe(true);
    expect(isPaneNavEvent(at(elsewhere))).toBe(false);
  });

  it('a terminal in a pane layout gives it up; outside one it keeps it', () => {
    expect(terminalTakesKey(at(inPanes))).toBe(false);
    expect(unclaimedTerminalKey(at(inPanes), true)).toBe('pass');
    expect(shouldYieldToTerminal(at(inPanes), focusIn)).toBe(false);
    expect(terminalTakesKey(at(elsewhere))).toBe(true);
  });
});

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

  it(`refuses ${TERMINAL_ESCAPE_CHORD}, the app's way out`, () => {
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

/**
 * What happens to a key xterm did NOT turn into program input. It used to fall through to the page
 * and then to WebView2's accelerators: Ctrl+Shift+R reloaded the app out from under a running
 * program, Ctrl+Shift+I/C opened DevTools, Ctrl+= zoomed. A focused terminal keeps those; it must
 * still let through everything that types text, or AltGr and IME input would break.
 */
describe('unclaimedTerminalKey', () => {
  it.each([
    ['r', { ctrlKey: true, shiftKey: true }],   // hard reload
    ['R', { ctrlKey: true, shiftKey: true }],
    ['I', { ctrlKey: true, shiftKey: true }],   // DevTools
    ['J', { ctrlKey: true, shiftKey: true }],
    ['=', { ctrlKey: true }],                   // zoom
    ['-', { ctrlKey: true }],
    ['0', { ctrlKey: true }],
    ['p', { ctrlKey: true, shiftKey: true }],
    ['1', { ctrlKey: true }],
    ['F13', {}],
    ['ArrowUp', { ctrlKey: true, shiftKey: true }]
  ])('keeps %s from the browser', (k, mods) => {
    expect(unclaimedTerminalKey(key(k, mods), true)).toBe('swallow');
  });

  it.each([
    ['v', { ctrlKey: true }],
    ['V', { ctrlKey: true, shiftKey: true }],
    ['Insert', { shiftKey: true }]
  ])('leaves %s to the browser so its native paste event reaches the program', (k, mods) => {
    expect(unclaimedTerminalKey(key(k, mods), true)).toBe('paste');
  });

  it.each([
    ['C', { ctrlKey: true, shiftKey: true }],
    ['Insert', { ctrlKey: true }]
  ])('copies the selection on %s (Ctrl+Shift+C used to open the DevTools inspector)', (k, mods) => {
    expect(unclaimedTerminalKey(key(k, mods), true)).toBe('copy');
  });

  it('does not take Ctrl+C as copy: it is the program\'s interrupt', () => {
    expect(isTerminalCopyChord(key('c', { ctrlKey: true }))).toBe(false);
  });

  it('does not take Win/Meta+V (OS clipboard history) as a paste', () => {
    expect(isTerminalPasteChord(key('v', { metaKey: true }))).toBe(false);
  });

  it.each([
    ['a', {}],
    ['A', { shiftKey: true }],
    ['Control', { ctrlKey: true }],
    ['Shift', { shiftKey: true }],
    ['Dead', {}],
    ['Process', {}]
  ])('passes %s, which may still type text', (k, mods) => {
    expect(unclaimedTerminalKey(key(k, mods), true)).toBe('pass');
  });

  it('passes AltGr (Ctrl+Alt on Windows), which types @, \u20ac and { on many layouts', () => {
    expect(unclaimedTerminalKey(key('q', { ctrlKey: true, altKey: true }), true)).toBe('pass');
    // Off Windows Ctrl+Alt is a real chord, kept from the browser like any other.
    expect(unclaimedTerminalKey(key('q', { ctrlKey: true, altKey: true }), false)).toBe('swallow');
  });

  it('passes an IME composition', () => {
    expect(unclaimedTerminalKey(key('a', { isComposing: true } as Partial<KeyboardEvent>), true)).toBe('pass');
  });

  it(`passes ${TERMINAL_ESCAPE_CHORD}, which is the app's (window-keys.ts) and never reaches the terminal`, () => {
    expect(unclaimedTerminalKey(key('Tab', { ctrlKey: true, shiftKey: true }), true)).toBe('pass');
  });
});
