import { describe, it, expect } from 'vitest';
import { resolveChatEscapeAction, resolveChatCtrlC } from './chat-escape';

/**
 * Escape mid-turn on /claude used to fall through to onClose, which killed the pipes
 * process and forgot its transcript — one "get me out" keystroke destroying running
 * work. With no interrupt behind the key, a running turn must background instead.
 */
describe('resolveChatEscapeAction', () => {
  it('aborts when the provider has an interrupt and a turn is running', () => {
    expect(resolveChatEscapeAction(true, true, true)).toBe('abort');
  });

  it('backgrounds a running turn that has no interrupt (Claude)', () => {
    expect(resolveChatEscapeAction(true, false, true)).toBe('background');
  });

  it('closes only when idle, whatever the abort/background wiring', () => {
    expect(resolveChatEscapeAction(false, true, true)).toBe('close');
    expect(resolveChatEscapeAction(false, false, true)).toBe('close');
    expect(resolveChatEscapeAction(false, false, false)).toBe('close');
  });

  it('closes a running turn when there is no way out but close (no background wired)', () => {
    expect(resolveChatEscapeAction(true, false, false)).toBe('close');
  });
});

describe('resolveChatCtrlC', () => {
  const idle = { hasSelection: false, isProcessing: false, hasInput: false, armed: false };
  it('copies whenever text is selected, even mid-turn', () => {
    expect(resolveChatCtrlC({ ...idle, hasSelection: true, isProcessing: true })).toBe('copy');
  });
  it('stops a running turn', () => {
    expect(resolveChatCtrlC({ ...idle, isProcessing: true, hasInput: true })).toBe('abort');
  });
  it('clears typed text before anything else when idle', () => {
    expect(resolveChatCtrlC({ ...idle, hasInput: true, armed: true })).toBe('clear');
  });
  it('needs a second press to exit an idle, empty chat', () => {
    expect(resolveChatCtrlC(idle)).toBe('arm');
    expect(resolveChatCtrlC({ ...idle, armed: true })).toBe('exit');
  });
});
