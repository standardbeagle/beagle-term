import { describe, it, expect } from 'vitest';
import { isShiftEnterCompanion, shiftEnterSequence, SHIFT_ENTER_NEWLINE } from './terminal-shift-enter';

function key(type: string, init: Partial<KeyboardEvent>): KeyboardEvent {
  return { type, key: 'Enter', shiftKey: false, ctrlKey: false, altKey: false, metaKey: false, isComposing: false, ...init } as KeyboardEvent;
}

/**
 * xterm.js sends `\r` for Shift+Enter, the same as Enter, so Claude Code in a terminal submitted
 * the prompt instead of starting a new line.
 */
describe('Shift+Enter in a terminal', () => {
  it('sends Alt+Enter (ESC CR) — what Claude Code\'s /terminal-setup binds — for a plain Shift+Enter', () => {
    expect(SHIFT_ENTER_NEWLINE).toBe('\u001b\r');
    expect(shiftEnterSequence(key('keydown', { shiftKey: true }), 'newline')).toBe('\x1b\r');
  });

  it('leaves Enter, and Shift+Enter with another modifier, to xterm', () => {
    expect(shiftEnterSequence(key('keydown', {}), 'newline')).toBeNull();
    expect(shiftEnterSequence(key('keydown', { shiftKey: true, ctrlKey: true }), 'newline')).toBeNull();
    expect(shiftEnterSequence(key('keydown', { shiftKey: true, altKey: true }), 'newline')).toBeNull();
    expect(shiftEnterSequence(key('keydown', { shiftKey: true, metaKey: true }), 'newline')).toBeNull();
  });

  it('never takes the key that completes an IME composition', () => {
    expect(shiftEnterSequence(key('keydown', { shiftKey: true, isComposing: true }), 'newline')).toBeNull();
  });

  it('sends nothing of its own under the "enter" preference', () => {
    expect(shiftEnterSequence(key('keydown', { shiftKey: true }), 'enter')).toBeNull();
    expect(isShiftEnterCompanion(key('keypress', { shiftKey: true }), 'enter')).toBe(false);
  });

  it('swallows the keypress after a taken keydown, so xterm does not also send \\r', () => {
    expect(isShiftEnterCompanion(key('keypress', { shiftKey: true }), 'newline')).toBe(true);
    expect(isShiftEnterCompanion(key('keydown', { shiftKey: true }), 'newline')).toBe(false);
    expect(isShiftEnterCompanion(key('keypress', {}), 'newline')).toBe(false);
  });
});
